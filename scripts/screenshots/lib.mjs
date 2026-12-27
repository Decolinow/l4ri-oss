import { chromium } from 'playwright-core';
import fs from 'node:fs'; import path from 'node:path';
import sharp from 'sharp';
import { nameMasks, MARKER_MASKS } from './display-names.mjs';
import { demoAccount, initialsOf, buildProfileMasks, SHOWN_PASSWORD } from './demo-account.mjs';
/** The fictional account that every picture shows (login, display name, e-mail); see demo-account.mjs. */
export const DEMO = demoAccount();
export { SHOWN_PASSWORD };
export const WEB = process.env.LARI_URL || 'http://localhost:5801';
export const API = process.env.LARI_API || 'http://localhost:5800';
export const OUT = process.env.OUT_DIR || path.resolve('out');
// The names of the real-test scripts work too; an unset variable is never assigned (assigning undefined to process.env stores the text "undefined").
for (const [name, alias] of [['LARI_ADMIN_USER', 'LARI_TEST_USER'], ['LARI_ADMIN_PASSWORD', 'LARI_TEST_PASSWORD'], ['LARI_STAFF_PASSWORD', 'LARI_TEST_PASSWORD2']]) if (!process.env[name] && process.env[alias]) process.env[name] = process.env[alias];
if (!process.env.LARI_ADMIN_PASSWORD) throw new Error('Set LARI_ADMIN_PASSWORD to the throwaway password of the administrator (see scripts/screenshots/README.md).');
/** The administrator that takes the pictures: the scenes say DEMO.login (the synthetic data set); LARI_ADMIN_USER names the real one on a live stack. */
export const ADMIN_USER = process.env.LARI_ADMIN_USER || DEMO.login;
/** Addresses that must not appear in a picture (comma separated, address=replacement): replaced in the text of every page before it is photographed. */
const MASKS = (process.env.LARI_MASK || '').split(',').filter(Boolean).map(x => x.split('='));
/** The avatar of the account menu shows initials of the real display name: they are replaced by these. */
export const MASK_INITIALS = initialsOf(DEMO.displayName);
/** The second fictional person of the pictures: the plain user (LARI_TEST_USER2 on the live stack) that scenes sign in as when the administrator must not. */
export const STAFF = Object.freeze({ login: 'chloe.diaz', displayName: 'Chloe Diaz', email: 'chloe.diaz@example.test' });
const personaOf = (userName) => (userName === STAFF.login ? STAFF : DEMO);
const profileMasksBy = new Map();
/** The e-mail address, the display name and the login of the signed-in administrator are always replaced (by the fictional account), whatever LARI_MASK says, so that no image shows who took it. */
async function profileMask(token, userName) {
  if (profileMasksBy.has(userName)) return profileMasksBy.get(userName);
  let masks = [];
  try {
    const me = await api('GET', '/api/auth/me', token);
    masks = buildProfileMasks(me, realLogin(userName), personaOf(userName));
    // The memory map labels its user node with the account id (clipped to 22 characters in the picture): no image shows an account id, the node reads "You" as in the entities view.
    if (typeof me?.userId === 'string' && me.userId.length > 22) masks.push([me.userId.slice(0, 21).trimEnd() + '…', 'You'], [me.userId, 'You']);
  } catch { /* the explicit LARI_MASK still applies */ }
  profileMasksBy.set(userName, masks);
  return masks;
}
fs.mkdirSync(OUT, { recursive: true });
export async function launch() {
  return chromium.launch(process.env.CHROME_PATH ? { executablePath: process.env.CHROME_PATH, headless: true } : { channel: 'chrome', headless: true });
}
export async function newPage(browser, { width = 1440, height = 900, dark = false, theme, state } = {}) {
  const ctx = await browser.newContext({ viewport: { width, height }, deviceScaleFactor: 1, colorScheme: dark ? 'dark' : 'light', storageState: state, locale: 'en-US', timezoneId: 'UTC' });
  ctx.setDefaultTimeout(12000);
  // The account's stored preferences (theme, density, text size) must neither decide how a picture looks nor be changed by the dark and phone scenes:
  // the host answers an empty document and a save is acknowledged, so every picture starts from the defaults plus the scene's own local choice.
  await ctx.route('**/api/auth/me/preferences', (route) => route.fulfill({
    status: 200, contentType: 'application/json', headers: { 'access-control-allow-origin': '*', 'access-control-allow-headers': '*', 'access-control-allow-methods': '*' },
    body: JSON.stringify({ preferences: {}, updatedAt: null }),
  }));
  const page = await ctx.newPage();
  if (theme) await ctx.addInitScript((t) => { try { localStorage.setItem('lari.theme-mode', t); } catch {} }, theme);
  return page;
}
export async function shot(page, slug, opts = {}) {
  const raw = path.join(OUT, slug + '.raw.png');
  if (opts.cdp) { const c = await page.context().newCDPSession(page); const { data } = await c.send('Page.captureScreenshot', { format: 'png' }); fs.writeFileSync(raw, Buffer.from(data, 'base64')); } else await page.screenshot({ path: raw, ...opts });
  const buf = await sharp(raw).png({ palette: true, quality: 90, compressionLevel: 9, effort: 10, colours: 256 }).toBuffer();
  fs.writeFileSync(path.join(OUT, slug + '.png'), buf); fs.unlinkSync(raw);
  console.log('shot', slug, Math.round(buf.length / 1024) + ' KB');
}
export async function api(method, url, token, body) {
  const res = await fetch(API + url, { method, headers: { 'content-type': 'application/json', ...(token ? { authorization: 'Bearer ' + token } : {}) }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text(); let json; try { json = JSON.parse(text); } catch { json = text; }
  if (!res.ok) throw new Error(`${method} ${url} -> ${res.status} ${text.slice(0, 300)}`);
  return json;
}
/** The login on the host of a fictional name: the demo account is the administrator, the second persona the plain user of the real tests (LARI_STAFF_USER or LARI_TEST_USER2). */
function realLogin(userName) {
  if (userName === DEMO.login) return ADMIN_USER;
  if (userName === STAFF.login) return process.env.LARI_STAFF_USER || process.env.LARI_TEST_USER2 || userName;
  return userName;
}
export const USER_PASSWORD = process.env.LARI_STAFF_PASSWORD;
export const mask = (text) => MASKS.reduce((t, [a, b]) => t.split(a).join(b), text);
const TOKEN_CACHE = path.join(OUT, '.tokens.json');
export async function tokenFor(userName, tenantId = 'default') {
  let cache = {}; try { cache = JSON.parse(fs.readFileSync(TOKEN_CACHE, 'utf8')); } catch {}
  const key = API + '|' + userName + '|' + tenantId, hit = cache[key];
  if (hit && new Date(hit.expiresAt).getTime() - Date.now() > 600_000) return hit.token;
  userName = realLogin(userName);
  const password = userName === ADMIN_USER ? process.env.LARI_ADMIN_PASSWORD : USER_PASSWORD;
  const r = await api('POST', '/api/auth/login', null, { tenantId, userName, password });
  cache[key] = { token: r.accessToken, expiresAt: r.expiresAt }; fs.writeFileSync(TOKEN_CACHE, JSON.stringify(cache));
  return r.accessToken;
}
/** A page that is already signed in: the app keeps its token in sessionStorage, so it is set before the first script runs. */
export async function authedPage(browser, userName, { tenant = 'default', ...opts } = {}) {
  const token = await tokenFor(userName, tenant);
  const page = await newPage(browser, opts);
  await page.context().addInitScript(([k, t, v, tn]) => { try { sessionStorage.setItem(k, v); sessionStorage.setItem(t, tn); } catch {} }, ['lari.access_token', 'lari.tenant', token, tenant]);
  page.token = token;
  const staffReal = realLogin(STAFF.login), ALL = [...nameMasks(), ...MASKS, ...(await profileMask(token, userName)), ...(staffReal !== STAFF.login && userName === DEMO.login ? [['@' + staffReal, '@' + STAFF.login], [staffReal + '@', STAFF.login + '@'], [staffReal, STAFF.displayName]] : [])];
  // A login is printed as "@" plus the login in two text nodes (the Users list), so a login that equals the display name must be told apart by its "@" neighbour.
  const atLogins = [[realLogin(userName), personaOf(userName).login], ...(staffReal !== STAFF.login && userName === DEMO.login ? [[staffReal, STAFF.login]] : [])];
  await page.context().addInitScript(([masks, initials, atMasks, regexes]) => {
    const swap = (t) => masks.reduce((x, [a, b]) => x.split(a).join(b), regexes.reduce((x, [src, flags, to]) => x.replace(new RegExp(src, flags), to), t));
    const swapAt = (t) => atMasks.reduce((x, [a, b]) => (x === a ? b : x), t);
    const walk = (root) => {
      const w = document.createTreeWalker(root, NodeFilter.SHOW_TEXT); let n;
      while ((n = w.nextNode())) {
        const after = n.previousSibling?.nodeType === 3 && n.previousSibling.nodeValue.endsWith('@');
        const t = swap(after ? swapAt(n.nodeValue) : n.nodeValue); if (t !== n.nodeValue) n.nodeValue = t;
      }
      root.querySelectorAll?.('input,textarea').forEach((e) => { const v = swap(e.value || ''); if (v !== e.value) e.value = v; });
      root.querySelectorAll?.('.user-menu__avatar, .message--user .message__avatar').forEach((e) => { if (e.textContent !== initials) e.textContent = initials; });
    };
    // A value that a framework sets on an input is a property change and no mutation: a timer covers it
    const start = () => { walk(document.body); new MutationObserver(() => walk(document.body)).observe(document.body, { childList: true, subtree: true, characterData: true }); setInterval(() => walk(document.body), 250); };
    if (document.body) start(); else document.addEventListener('DOMContentLoaded', start);
  }, [ALL, initialsOf(personaOf(userName).displayName), atLogins, MARKER_MASKS.map(([re, to]) => [re.source, re.flags, to])]);
  return page;
}
/** Sizes the window to the page (between min and max height) so that the picture is the whole screen, not a scrolled part. */
export async function fit(page, { min = 900, max = 1500, pad = 28 } = {}) {
  const width = page.viewportSize().width;
  await page.setViewportSize({ width, height: Math.max(3000, max + 400) }); await page.waitForTimeout(400);
  const bottom = await page.evaluate(() => {
    let m = 0;
    for (const e of document.querySelectorAll('body *')) {
      const s = getComputedStyle(e); if (s.position === 'fixed' || s.visibility === 'hidden' || s.display === 'none') continue;
      const r = e.getBoundingClientRect(); if (r.height === 0 || r.height >= innerHeight * 0.9 || r.bottom >= innerHeight - 60) continue; if (r.bottom > m) m = r.bottom;
    }
    return m;
  });
  const h = Math.min(max, Math.max(min, Math.ceil(bottom + pad)));
  await page.setViewportSize({ width, height: h }); await page.waitForTimeout(400);
  return h;
}
export async function settle(page, ms = 900) {
  await page.waitForLoadState('networkidle').catch(() => {});
  await page.waitForFunction(() => !/Loading|Preparing/.test(document.body.innerText.slice(0, 4000)) || true, null, { timeout: 2000 }).catch(() => {});
  await page.waitForTimeout(ms);
}

/** Runs fn with the host in the multi-tenant mode (a second tenant can only be signed in to there) and puts the mode back afterwards: a single-tenant host (the live community stack) is switched for the length of the scene. */
export async function inMultiTenant(fn) {
  const t = await tokenFor(DEMO.login);
  const before = (await api('GET', '/api/admin/tenants', t)).tenantMode;
  if (before !== 'MultiTenant') await api('PUT', '/api/admin/tenants/mode', t, { tenantMode: 'MultiTenant' });
  try { return await fn(); }
  finally { if (before !== 'MultiTenant') await api('PUT', '/api/admin/tenants/mode', t, { tenantMode: before }); }
}

/** Replaces the names of the real-test base data (display-names.mjs) in the text of every page of a browser context that does not use authedPage (the Grafana legends, tables and variables). */
export async function maskNamesIn(ctx) {
  await ctx.addInitScript(([pairs, regexes]) => {
    const swap = (t) => pairs.reduce((x, [a, b]) => x.split(a).join(b), regexes.reduce((x, [src, flags, to]) => x.replace(new RegExp(src, flags), to), t));
    const walk = (root) => {
      const w = document.createTreeWalker(root, NodeFilter.SHOW_TEXT); let n;
      while ((n = w.nextNode())) { const t = swap(n.nodeValue); if (t !== n.nodeValue) n.nodeValue = t; }
      root.querySelectorAll?.('input,textarea').forEach((e) => { const v = swap(e.value || ''); if (v !== e.value) e.value = v; });
    };
    const start = () => { walk(document.body); new MutationObserver(() => walk(document.body)).observe(document.body, { childList: true, subtree: true, characterData: true }); setInterval(() => walk(document.body), 250); };
    if (document.body) start(); else document.addEventListener('DOMContentLoaded', start);
  }, [[...nameMasks(), ...MASKS], MARKER_MASKS.map(([re, to]) => [re.source, re.flags, to])]);
}
