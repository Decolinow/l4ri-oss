// Phase A: a fresh API. First access, administrator creation, sign-in screens, splash screens.
import { launch, newPage, shot, api, WEB, OUT, DEMO, SHOWN_PASSWORD } from './lib.mjs';
import fs from 'node:fs';
const PASSWORD = process.env.LARI_ADMIN_PASSWORD; if (!PASSWORD) throw new Error('LARI_ADMIN_PASSWORD');
const b = await launch();
let p = await newPage(b);
await p.goto(WEB); await p.getByLabel('Username').waitFor();
await p.getByLabel('Username').fill(DEMO.login);
await p.getByLabel('Display name').fill(DEMO.displayName);
await p.getByLabel('Email').fill(DEMO.email);
// The picture shows a fixed placeholder, so the length of the real password is not visible; the real one is typed after it.
await p.getByLabel('Password').fill(SHOWN_PASSWORD);
await p.waitForTimeout(1800); // the password hint animates in
await shot(p, 'access-first-access');
await p.getByLabel('Password').fill(PASSWORD);
await p.getByRole('button', { name: /Create administrator account/ }).click();
await p.waitForTimeout(4000);
console.log('after bootstrap url', p.url());
await p.context().storageState({ path: path_('state-admin-single.json') });
function path_(n) { return OUT + '/' + n; }
await b.close();
