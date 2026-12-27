// Regenerates docs/frontend/screenshots.md from gallery-data.mjs. Usage: node gen-gallery.mjs <repository root>
import fs from 'node:fs'; import path from 'node:path';
import { SECTIONS, SHOTS } from './gallery-data.mjs';
const wt = process.argv[2]; const pad = (n) => String(n).padStart(2, '0');
const entries = SHOTS.map((s, i) => { const [slug, stem, sec, title, alt, route, state, data, theme, caption] = s; const n = i + 1; return { slug, n, file: `${pad(n)}-${stem}.png`, sec, title, alt, route, state, data, theme, caption, anchor: `${n}-${title.toLowerCase().replace(/[^a-z0-9 \-]/g, '').trim().replace(/ /g, '-')}` }; });
const have = (e) => fs.existsSync(path.join(wt, 'docs/screenshots/ui', e.file)); // an image that is missing is described, not linked (the link check would fail)
const by = Object.fromEntries(entries.map(e => [e.slug, e]));
const img = (slug, prefix = '../screenshots/ui/') => `${prefix}${by[slug].file}`;
const ANCH = { 'approval-in-the-conversation': 'chat-approval-pending', 'approvals-pending': 'approvals-pending', secrets: 'secrets', tenants: 'tenants-list', 'memory-user-memories': 'memory-user-memories', 'storage-and-health': 'system-storage-health', 'run-trace-hook-events': 'runs-trace-hooks', 'phone-a-table': 'responsive-admin-users-phone', 'host-agent-customized': 'agents-host-agent-editor', 'security-audit': 'audit', 'memory-policy-graph-extraction': 'memory-policy-graph-extraction' };

const eol = {}; const CRLF = String.fromCharCode(13, 10); const rd = (p) => { const t = fs.readFileSync(path.join(wt, p), 'utf8'); eol[p] = t.includes(CRLF); return t.split(CRLF).join(String.fromCharCode(10)); }; const wr = (p, s) => fs.writeFileSync(path.join(wt, p), eol[p] ? s.split(String.fromCharCode(10)).join(CRLF) : s);
// ---------- screenshots.md
const old = rd('docs/frontend/screenshots.md');
const navStart = old.indexOf('## Navigation map'); const navMap = old.slice(navStart, old.indexOf(String.fromCharCode(10) + '## ', navStart + 5)).trimEnd();
const fixAnch = (t) => t.replace(/\]\(#([a-z-]+)\)/g, (m, k) => ANCH[k] ? `](#${by[ANCH[k]].anchor})` : m);
const secOrder = Object.keys(SECTIONS);
let gallery = '';
const sub = { kai: { 'agents-list': 'Agents', 'runs-history': 'Agent Runs', 'approvals-pending': 'Approvals', 'rag-collections': 'RAG', 'memory-governance': 'Memory', skills: 'Skills and prompts' }, setup: { 'system-settings': 'System', 'tenants-list': 'Tenants', secrets: 'Secrets', 'pricing-model-prices': 'Pricing', placeholders: 'Placeholders' }, admin: { users: 'Users', 'integrations-api-tools': 'Integrations', 'storage-preferences': 'Storage', 'analytics-usage': 'Analytics' } };
for (const s of secOrder) {
  gallery += `\n## ${SECTIONS[s][0]}\n\n${SECTIONS[s][1]}\n`;
  for (const e of entries.filter(x => x.sec === s)) {
    if (sub[s]?.[e.slug]) gallery += `\n### ${sub[s][e.slug]}\n`;
    gallery += `\n#### ${e.n}. ${e.title}\n\n${have(e) ? `![${e.alt}](../screenshots/ui/${e.file})` : `*${e.alt}.*`}\n\n${fixAnch(e.caption)}\n`;
  }
}
const scriptRows = entries.map(e => `| ${e.n} | \`${e.file}\` | \`${e.route}\` | ${e.state} | ${e.data} | ${e.theme} |`).join('\n');
const _unusedKeptRows = entries.filter(e => e.data.startsWith('Kept from') || e.slug === 'chat-thinking' || e.slug === 'access-first-access').map(e => `- [\`${e.file}\`](#${e.anchor}): ${e.title}`).join(String.fromCharCode(10));
const toc = secOrder.map(s => `[${SECTIONS[s][0]}](#${SECTIONS[s][0].toLowerCase().replace(/[^a-z0-9 \-]/g, '').trim().replace(/ /g, '-')})`).join(' · ');
const doc = `← [Frontend](index.md) · [Documentation home](../README.md)

# Screenshot gallery

This page shows what the community web application looks like and what each screen offers, so you can judge the system without installing it. The screens come from the reference host ([\`frontend/apps/oss-web\`](../../frontend/apps/oss-web/src/main.tsx)) running the shared [\`@lari/web\`](../../frontend/packages/web/README.md) shell against the community API in \`Lari/Lari.AI.Api\`. There are ${entries.filter(have).length} images, numbered in navigation order and named \`NN-area-screen.png\` in [\`docs/screenshots/ui\`](../screenshots/ui/).

- [How the screenshots were made](#how-the-screenshots-were-made) · [Screenshot script](#screenshot-script)
- [Navigation map](#navigation-map)
- ${toc}

## How the screenshots were made

- **Host and build.** Every image is taken from the production build of the reference host (\`frontend/apps/oss-web\`, the web image of the community stack) in headless Chrome driven by Playwright, at 1440 pixels wide (the window as tall as the page, up to a limit), at phone (390 px) and tablet (820 px) widths where the name says so, and in the dark theme where it says so. Each PNG is palette-optimized to stay under about 250 KB.
- **A running stack with data.** The screens that are not listed under **Two sources** below come from the community stack (web on port 3000, API on port 8080) with MongoDB, Redis, Qdrant, Neo4j, Loki and Prometheus, real chat and embedding providers and a small safety budget. The replies are model answers, the traces are traces of real runs, the documents are embedded by a provider and the graph is filled by entity extraction. Provider keys are write-only and no image shows or types one.
- **Names.** The demo base data of the real tests keeps technical names (a \`lari-demo-\` prefix and \`fixture:\` markers). The harness replaces them in the page text before every capture (\`display-names.mjs\`), so the pictures show names such as Support Triage or Product Docs; the stack itself is not renamed. The analytics pictures come from a separate tenant, Northwind Outfitters (\`live-usage.mjs\`), so that the ledger of the main tenant is not touched.
- **Demo data.** A set of demo agents (including a triage agent that delegates to other agents and an extractor with a response schema), RAG collections built from this documentation with their entity graph, a memory policy, six fictional memories of the demo user with their extracted graph (the script live-memories.mjs, removed again after the capture), API tools and an MCP server, skills and prompts, budgets, and more than a hundred runs with approvals, background actions, delegation, hook events, budget refusals and a large input. Two users exist, the administrator who takes the pictures and a viewer-role user; the administrator's e-mail address is replaced by a test address in the page text before each shot.
- **What the capture does.** The scenes read the live data and change nothing, except a few short chat messages with inexpensive models: a question to the automatic agent, a message to an agent that saves a memory and searches the documentation, a reasoning puzzle, a 30,000-character message (the long-input images), a call of a tool that needs an approval, which is held and left waiting, a request that makes the default agent ask the user two questions, which are then skipped, and one test extraction of a pasted text on the Memory Graph tab (a billed preview that saves nothing). Everything else is a click-through that does not save.
- **Two sources.** The images of the list and table screens (${entries.filter((e) => e.data.startsWith('Synthetic demo host')).length} of them: Agents, Approvals, Agent Runs, RAG, Memory, Skills, Prompts, Users, Integrations, Storage, Analytics, Tenants, Secrets, Pricing, Placeholders, Budgets, Audit and the access profile list) come from the synthetic demo host: a fictional shop, Northwind Outfitters, made by \`scripts/screenshots/seed1.mjs\` to \`seed8.mjs\` on an in-memory API with the offline \`local-echo\` model, with no real provider, no real data and no credential. Their "Data it needs" column starts with "Synthetic demo host", and their counts and names differ from the live-stack images around them (fewer agents, runs and documents). The other images come from the live stack. Both kinds are taken at the same widths, and the lists of both follow the [adaptive list](adaptive-lists.md) layout (no sideways scrolling).
- **States the live data cannot show.** A few images (the first-access form, the tenant switcher of a multi-tenant host, module dialogs on a keyless host, the duplicate-upload notice and similar states) come from a synthetic host with the offline \`local-echo\` client; the "Data it needs" column of the [script](#screenshot-script) says which. Animations are frozen mid-cycle (no GIF or video). The images are illustrative snapshots; the source and the [administration screens reference](administration.md) are authoritative.

${navMap}
${gallery}
## Screenshot script

How to take the gallery again. The numbers, file names and screens below are the whole script: one row per image, in the order of the gallery. The capture is deterministic when the data set is the same, because every image starts from a fresh page signed in as Ada Admin.

0. **One command** (maintainers): \`node scripts/screenshots/retake.mjs\` signs in with the \`LARI_TEST_*\` or \`LARI_ADMIN_*\` variables, takes every image in a safe order into a temporary folder, copies them to \`docs/screenshots/ui\`, regenerates this page and runs the documentation checks (\`--no-copy\` only takes them, \`--only <scene...>\` takes some). The numbered steps below are what it does.
1. Have a running stack with the data described above (a web host and an API: the community stack) and an administrator's throwaway credentials. Install the harness packages: \`npm install --no-save --prefix scripts/screenshots playwright-core sharp\`.
2. Set \`LARI_URL\`, \`LARI_API\`, \`LARI_ADMIN_USER\`, \`LARI_ADMIN_PASSWORD\` (and \`LARI_STAFF_PASSWORD\`, \`LARI_MASK\` to hide an address, \`OUT_DIR\`, \`CHROME_PATH\`) and run the scenes from \`scripts/screenshots\` with \`node capture.mjs [scene...]\` (the Grafana scenes also need the local Grafana on port 3001; its admin password is read at run time from the state file of the local stack, or from \`GRAFANA_ADMIN_PASSWORD\`, and is never printed or written) (see its README). Take the pages first and the chat scenes last: five of them start one real run each and one leaves an approval waiting.
3. Take the images in the order of the table at 1440 x 900 (taller when the page is taller), as the administrator, in a fresh browser context. A dialog image keeps the page behind it. The window size, the theme and the viewport of each row are in the last column. Dark images set the stored theme \`lari.theme-mode\` to \`dark\`.
4. Take the first-access image on a fresh API (no user) and the images that need a synthetic or multi-tenant host as the data column says, following the harness README.
5. Review every image for personal data, secrets, clipped columns, duplicate headings, loaders and the right theme, and keep each file under about 250 KB.

| # | File | Screen / route | State to capture | Data it needs | Theme / viewport |
| --- | --- | --- | --- | --- | --- |
${scriptRows}
`;
wr('docs/frontend/screenshots.md', doc);

