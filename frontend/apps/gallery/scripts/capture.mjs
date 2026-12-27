#!/usr/bin/env node

/**
 * Builds and serves the gallery, then writes one PNG per section for dark/light x desktop/mobile, a tokens.json with
 * the resolved design tokens, and a summary.json with console errors and horizontal overflow per section.
 *
 *   node scripts/capture.mjs <outDir> [--chrome <path>] [--only id,id] [--skip-build] [--strict] [--port 4173]
 *
 * The browser comes from --chrome, LARI_CHROME_PATH or CHROME_PATH, otherwise a system Chrome in a standard location.
 * With --strict the exit code is 1 when any section logs a console error or overflows horizontally at mobile width.
 * Nothing is written outside <outDir>. compare.mjs checks these images against the approved ones in baselines/.
 */
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const appRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const distRoot = path.join(appRoot, 'dist');

function parseArguments(argv) {
  const options = { out: null, chrome: null, only: null, skipBuild: false, strict: false, port: 4173 };
  for (let i = 0; i < argv.length; i += 1) {
    const argument = argv[i];
    if (argument === '--chrome') options.chrome = argv[++i];
    else if (argument === '--only') options.only = argv[++i].split(',').filter(Boolean);
    else if (argument === '--port') options.port = Number(argv[++i]);
    else if (argument === '--skip-build') options.skipBuild = true;
    else if (argument === '--strict') options.strict = true;
    else if (argument === '--out') options.out = argv[++i];
    else if (!argument.startsWith('--') && !options.out) options.out = argument;
    else throw new Error(`Unknown argument: ${argument}`);
  }
  if (!options.out) throw new Error('Usage: node scripts/capture.mjs <outDir> [--chrome <path>] [--only ids] [--skip-build] [--strict]');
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

function buildGallery() {
  const npm = process.platform === 'win32' ? 'npm.cmd' : 'npm';
  const result = spawnSync(npm, ['run', 'build'], { cwd: appRoot, stdio: 'inherit', shell: process.platform === 'win32' });
  if (result.status !== 0) throw new Error('Gallery build failed.');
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

const variants = [
  { name: 'dark-desktop-1440x900', theme: 'dark', viewport: { width: 1440, height: 900 }, mobile: false },
  { name: 'light-desktop-1440x900', theme: 'light', viewport: { width: 1440, height: 900 }, mobile: false },
  { name: 'dark-mobile-390x844', theme: 'dark', viewport: { width: 390, height: 844 }, mobile: true },
  { name: 'light-mobile-390x844', theme: 'light', viewport: { width: 390, height: 844 }, mobile: true },
];

const options = parseArguments(process.argv.slice(2));
const outDir = path.resolve(options.out);
if (!options.skipBuild) buildGallery();
if (!fs.existsSync(path.join(distRoot, 'index.html'))) throw new Error('dist/index.html is missing. Build the gallery first.');
fs.mkdirSync(outDir, { recursive: true });

const server = await serveDist(options.port);
const base = `http://127.0.0.1:${options.port}/`;
const browser = await chromium.launch({ executablePath: findChrome(options.chrome), args: ['--no-sandbox'] });

async function newContext(variant) {
  const context = await browser.newContext({ viewport: variant.viewport, colorScheme: variant.theme, deviceScaleFactor: 1, locale: 'en-US', timezoneId: 'UTC', isMobile: variant.mobile, hasTouch: variant.mobile });
  await context.clock.setFixedTime(new Date('2026-01-15T12:00:00Z'));
  await context.addInitScript((theme) => { try { localStorage.setItem('lari.theme-mode', theme); } catch { /* storage unavailable */ } }, variant.theme);
  return context;
}

async function openSection(context, id, errors) {
  const page = await context.newPage();
  page.on('console', (message) => { if (message.type() === 'error') errors.push(`console: ${message.text().slice(0, 240)}`); });
  page.on('pageerror', (error) => errors.push(`pageerror: ${String(error).slice(0, 240)}`));
  page.on('requestfailed', (request) => errors.push(`requestfailed: ${request.url().slice(0, 160)}`));
  await page.goto(`${base}#/${id}`, { waitUntil: 'networkidle' });
  await page.waitForSelector(`[data-section="${id}"]`, { state: 'attached', timeout: 15000 });
  await page.waitForTimeout(/chart|dashboard/.test(id) ? 2500 : 700);
  return page;
}

const indexContext = await newContext(variants[1]);
const indexPage = await indexContext.newPage();
await indexPage.goto(`${base}#/index`, { waitUntil: 'networkidle' });
const allIds = await indexPage.$$eval('li a', (links) => links.map((link) => link.textContent));
await indexContext.close();
const ids = options.only ? allIds.filter((id) => options.only.includes(id)) : allIds;
if (ids.length === 0) throw new Error('No gallery sections matched.');

const entries = [];
for (const variant of variants) {
  const directory = path.join(outDir, variant.name);
  fs.mkdirSync(directory, { recursive: true });
  const context = await newContext(variant);
  for (const id of ids) {
    const errors = [];
    const entry = { variant: variant.name, section: id, file: `${variant.name}/${id}.png`, consoleErrors: [], horizontalOverflow: null, error: null };
    try {
      const page = await openSection(context, id, errors);
      await page.screenshot({ path: path.join(directory, `${id}.png`), fullPage: true, animations: 'disabled', caret: 'hide' });
      const dimensions = await page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, client: document.documentElement.clientWidth }));
      if (dimensions.scroll > dimensions.client + 1) entry.horizontalOverflow = `scrollWidth ${dimensions.scroll} > clientWidth ${dimensions.client}`;
      await page.close();
    } catch (error) {
      entry.error = String(error).slice(0, 300);
      entry.file = null;
    }
    entry.consoleErrors = [...new Set(errors)].slice(0, 8);
    entries.push(entry);
    console.log(`[gallery] ${variant.name} ${id}${entry.error ? ' FAILED' : ''}`);
  }
  await context.close();
}

const tokens = {};
for (const theme of ['light', 'dark']) {
  const context = await newContext(variants.find((variant) => variant.theme === theme && !variant.mobile));
  const page = await openSection(context, 'tokens-colors', []);
  tokens[theme] = await page.evaluate(() => {
    const body = getComputedStyle(document.body);
    const root = getComputedStyle(document.documentElement);
    return {
      defined: window.__lariTokens,
      resolved: window.__resolvedToken,
      cssVariables: Object.fromEntries(['--brand-600', '--ink-900', '--line', '--white', '--shadow-sm', '--sidebar-width', '--ease'].map((name) => [name, root.getPropertyValue(name).trim() || null])),
      body: { fontFamily: body.fontFamily, fontSize: body.fontSize, lineHeight: body.lineHeight, color: body.color, background: body.backgroundColor },
    };
  });
  await context.close();
}

// Computed height of every control in the form-system section, per density wrapper.
for (const theme of ['light', 'dark']) {
  const context = await newContext(variants.find((variant) => variant.theme === theme && !variant.mobile));
  const page = await openSection(context, 'lari-form-system', []);
  tokens[theme].controlHeights = await page.evaluate(() => {
    const kinds = {
      input: '.ant-input:not(textarea):not(.ant-input-search *)',
      select: '.ant-select',
      numberInput: '.ant-input-number',
      button: '.ant-btn',
    };
    const result = {};
    for (const wrapper of document.querySelectorAll('[data-density]')) {
      const density = wrapper.getAttribute('data-density');
      result[density] ??= {};
      for (const [kind, selector] of Object.entries(kinds)) {
        const heights = [...wrapper.querySelectorAll(selector)]
          .filter((element) => element.getBoundingClientRect().height > 0)
          .map((element) => Math.round(element.getBoundingClientRect().height * 100) / 100);
        if (heights.length) result[density][kind] = [...new Set([...(result[density][kind] ?? []), ...heights])].sort((a, b) => a - b);
      }
    }
    return result;
  });
  await context.close();
}
fs.writeFileSync(path.join(outDir, 'tokens.json'), `${JSON.stringify(tokens, null, 2)}\n`);

await browser.close();
server.close();

const failed = entries.filter((entry) => entry.error);
const withErrors = entries.filter((entry) => entry.consoleErrors.length > 0);
const overflow = entries.filter((entry) => entry.horizontalOverflow && entry.variant.includes('mobile'));
fs.writeFileSync(path.join(outDir, 'summary.json'), `${JSON.stringify({ sections: ids, variants: variants.map((variant) => variant.name), failed: failed.length, consoleErrors: withErrors.length, mobileOverflow: overflow.length, entries }, null, 2)}\n`);
console.log(`[gallery] ${ids.length} sections x ${variants.length} variants: ${failed.length} failed, ${withErrors.length} with console errors, ${overflow.length} mobile overflows. Output: ${outDir}`);
if (failed.length > 0 || (options.strict && (withErrors.length > 0 || overflow.length > 0))) process.exitCode = 1;
