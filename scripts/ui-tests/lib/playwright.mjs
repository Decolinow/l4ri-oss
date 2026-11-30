// Loads playwright-core without adding a dependency of its own: the screenshot tooling already installs it
// (`npm install --no-save --prefix scripts/screenshots playwright-core`). The first place that has it wins.
import { existsSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..', '..', '..');

/** Folders that may hold node_modules/playwright-core, most specific first. */
export function playwrightCandidates(env = process.env) {
  return [env.LARI_PLAYWRIGHT_DIR, join(root, 'scripts', 'ui-tests'), join(root, 'scripts', 'screenshots'), root].filter(Boolean).map((dir) => resolve(dir));
}

export function loadPlaywright(env = process.env) {
  for (const dir of playwrightCandidates(env)) {
    if (existsSync(join(dir, 'node_modules', 'playwright-core'))) return createRequire(join(dir, 'x.js'))('playwright-core');
  }
  throw new Error('playwright-core is not installed. Run: npm install --no-save --prefix scripts/screenshots playwright-core (or set LARI_PLAYWRIGHT_DIR to a folder that has it in node_modules).');
}

/** Chrome the way the screenshot tooling starts it: CHROME_PATH when set, the installed `chrome` channel otherwise. */
export async function launchBrowser({ headed = false, env = process.env } = {}) {
  const { chromium } = loadPlaywright(env);
  return chromium.launch(env.CHROME_PATH ? { executablePath: env.CHROME_PATH, headless: !headed } : { channel: 'chrome', headless: !headed });
}
