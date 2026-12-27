// Runs the scenes against the host named by LARI_URL / LARI_API (see README.md): `node capture.mjs [scene-name-prefix...]`.
// The scenes read the data that the host already holds; they create nothing except the chat messages of the chat scenes.
// Without arguments every scene runs in a safe order: the pages first, then the scenes that start a real run, then the scenes that read those conversations again.
import { launch } from './lib.mjs';
const parts = [];
for (const f of ['./scenes-a.mjs', './scenes-b.mjs', './scenes-c.mjs', './scenes-d.mjs', './scenes-e.mjs', './scenes-f.mjs', './scenes-g.mjs', './scenes-h.mjs', './scenes-i.mjs', './scenes-j.mjs', './scenes-k.mjs', './scenes-l.mjs']) { try { parts.push(await import(f)); } catch (e) { if (e.code !== 'ERR_MODULE_NOT_FOUND') throw e; } }
const all = Object.assign({}, ...parts.map(m => m.scenes));
const manual = new Set(parts.filter(m => m.manual).flatMap(m => Object.keys(m.scenes))); // synthetic-only states: run only by their full name
const RUNS = ['chat-streamed-reply', 'chat-thinking', 'chat-tool-call', 'chat-approval-pending', 'chat-user-question', 'chat-long-input'];
const AFTER = ['runs-trace-hooks','approvals-pending', 'approvals-deny-dialog', 'runs-trace', 'chat-tool-call-dark', 'chat-tool-result', 'chat-long-input-reopen', 'runs-trace-expanded', 'responsive-chat', 'chat-header-title', 'chat-composer-agent-selector', 'chat-settings-popover'];
const stage = (n) => (RUNS.includes(n) ? 1 : AFTER.some((a) => n === a || n.startsWith(a)) ? 2 : 0);
const want = process.argv.slice(2);
const names = (want.length ? Object.keys(all).filter(n => want.some(w => n === w || (!manual.has(n) && n.startsWith(w)))) : Object.keys(all).filter(n => !manual.has(n))).sort((a, b) => stage(a) - stage(b)); // stable: keeps the order of the files inside a stage
const browser = await launch();
let failed = 0;
for (const n of names) { try { await all[n]({ browser }); } catch (e) { failed++; console.log('FAILED', n, String(e.message).split('\n')[0]); } }
await browser.close();
if (failed) { console.log(`${failed} scene(s) failed`); process.exitCode = 1; }
