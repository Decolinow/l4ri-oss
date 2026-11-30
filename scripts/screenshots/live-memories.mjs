// The transient memories of the memory graph scenes on a live stack (`up` and `down`): node live-memories.mjs up | failing | recover | down | status
// `up` asks the documentation assistant to save six short, fictional memories for the signed-in administrator (one run, through the save_memory tool, as a
// person would) and waits until the graph extraction has finished the jobs; `down` erases the memories of that user and the conversation the run opened.
// Nothing real is stored: the people, the company and the places are invented. Needs LARI_API, LARI_ADMIN_USER and LARI_ADMIN_PASSWORD (or LARI_TEST_USER and LARI_TEST_PASSWORD).
import fs from 'node:fs'; import os from 'node:os'; import path from 'node:path';
const STATE = path.join(os.tmpdir(), 'lari-gallery-memory-policy.json');
const API = process.env.LARI_API || 'http://localhost:8080';
const USER = process.env.LARI_ADMIN_USER || process.env.LARI_TEST_USER, PASSWORD = process.env.LARI_ADMIN_PASSWORD || process.env.LARI_TEST_PASSWORD;
const AGENT = process.env.LARI_MEMORY_AGENT || 'lari-demo-docs-assistant';
if (!USER || !PASSWORD) throw new Error('Set LARI_ADMIN_USER and LARI_ADMIN_PASSWORD (see scripts/screenshots/README.md).');
export const MEMORIES = [
  { content: 'Trabalho na Northwind Outfitters desde 2022 e moro em Porto Alegre.', reason: 'Where the user works and lives', category: 'profile', importance: 5 },
  { content: 'Marina Duarte lidera o time de plataforma da Northwind Outfitters e é minha colega de equipe.', reason: 'A colleague of the user', category: 'profile', importance: 4 },
  { content: 'I use PostgreSQL and Qdrant for the search service at Northwind Outfitters.', reason: 'The stack the user works with', category: 'technology', importance: 4 },
  { content: 'My manager Tomas Lindgren prefers short written updates every Friday.', reason: 'A preference of the manager', category: 'preference', importance: 3 },
  { content: 'Viajo para Lisboa em março para a conferência DevOps Days.', reason: 'A trip the user plans', category: 'event', importance: 3 },
  { content: 'I no longer use MongoDB for new projects: the catalogue moved to PostgreSQL.', reason: 'A technology decision (negated)', category: 'technology', importance: 4 },
];
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function call(method, url, token, body) {
  const res = await fetch(API + url, { method, headers: { 'content-type': 'application/json', ...(token ? { authorization: 'Bearer ' + token } : {}) }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text(); let json; try { json = JSON.parse(text); } catch { json = text; }
  return { status: res.status, json };
}
const login = async () => (await call('POST', '/api/auth/login', null, { tenantId: 'default', userName: USER, password: PASSWORD })).json.accessToken;
const mode = process.argv[2] || 'status';
const token = await login();
if (mode === 'up') {
  const prompt = `Call save_memory exactly once for each item below, in the order listed, with exactly these arguments (content, reason, category, importance). Do not change the text, do not merge or skip items. Then reply with the single word done.\n${MEMORIES.map((m, i) => `${i + 1}. ${JSON.stringify(m)}`).join('\n')}`;
  const started = await call('POST', '/api/lari/runs', token, { input: prompt, agentName: AGENT });
  if (started.status !== 200) throw new Error('run refused: ' + started.status);
  const { runId, sessionId } = started.json; console.log('run', runId);
  for (let i = 0; i < 200; i++) { const ev = await call('GET', `/api/lari/runs/${runId}/events?afterSequence=0`, token); if (Array.isArray(ev.json) && ev.json.some((e) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(e.type))) break; await sleep(1000); }
  for (let i = 0; i < 120; i++) {
    const list = (await call('GET', '/api/lari/memories', token)).json; const st = (await call('GET', '/api/admin/memory/graph/status', token)).json;
    console.log('memories', Array.isArray(list) ? list.length : '?', 'jobs', JSON.stringify(st.jobs));
    const busy = Object.entries(st.jobs || {}).some(([k, v]) => /pending|running|queued|retry/i.test(k) && v > 0);
    if (Array.isArray(list) && list.length >= MEMORIES.length && !busy && i > 2) break; await sleep(5000);
  }
  if (sessionId) await call('DELETE', `/api/lari/sessions/${sessionId}`, token);
} else if (mode === 'failing') {
  // One more memory whose extraction fails for real: the tenant's extraction model is pointed at the offline echo provider, whose answer is not a graph, the memory is saved and its job ends as Failed.
  // `recover` puts the setting back and queues the failed jobs again.
  const policy = (await call('GET', '/api/admin/memory-policy', token)).json;
  fs.writeFileSync(STATE, JSON.stringify({ isEnabled: policy.isEnabled, retentionDays: policy.retentionDays ?? null, graphExtraction: policy.graphExtraction ?? null }));
  const ge = { ...(policy.graphExtraction ?? {}), provider: 'local-echo', model: 'echo' };
  console.log('policy', (await call('PUT', '/api/admin/memory-policy', token, { isEnabled: policy.isEnabled, retentionDays: policy.retentionDays ?? null, graphExtraction: { enabled: ge.enabled ?? 'inherit', provider: ge.provider, model: ge.model, verificationProvider: ge.verificationProvider ?? null, verificationModel: ge.verificationModel ?? null, verificationMode: ge.verificationMode ?? null, minConfidence: ge.minConfidence ?? null } })).status);
  const one = { content: 'I check the weekly shipping report every Monday morning before the planning meeting.', reason: 'A routine of the user', category: 'routine', importance: 3 };
  const started = await call('POST', '/api/lari/runs', token, { input: `Call save_memory exactly once with exactly these arguments (content, reason, category, importance): ${JSON.stringify(one)}. Then reply with the single word done.`, agentName: AGENT });
  if (started.status !== 200) throw new Error('run refused: ' + started.status);
  const { runId, sessionId } = started.json;
  for (let i = 0; i < 200; i++) { const ev = await call('GET', `/api/lari/runs/${runId}/events?afterSequence=0`, token); if (Array.isArray(ev.json) && ev.json.some((e) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(e.type))) break; await sleep(1000); }
  for (let i = 0; i < 90; i++) { const st = (await call('GET', '/api/admin/memory/graph/status', token)).json; console.log('jobs', JSON.stringify(st.jobs)); if (Object.entries(st.jobs || {}).some(([k, v]) => /failed|dead/i.test(k) && v > 0)) break; await sleep(5000); }
  if (sessionId) await call('DELETE', `/api/lari/sessions/${sessionId}`, token);
} else if (mode === 'recover') {
  const saved = JSON.parse(fs.readFileSync(STATE, 'utf8')); const ge = saved.graphExtraction ?? {};
  console.log('policy', (await call('PUT', '/api/admin/memory-policy', token, { isEnabled: saved.isEnabled, retentionDays: saved.retentionDays, graphExtraction: { enabled: ge.enabled ?? 'inherit', provider: ge.provider ?? null, model: ge.model ?? null, verificationProvider: ge.verificationProvider ?? null, verificationModel: ge.verificationModel ?? null, verificationMode: ge.verificationMode ?? null, minConfidence: ge.minConfidence ?? null } })).status);
  const jobs = (await call('GET', '/api/admin/memory/graph/jobs?state=Failed,Dead,SkippedBudget', token)).json?.items ?? [];
  console.log('retry', jobs.length, jobs.length === 0 ? 'nothing to retry' : (await call('POST', '/api/admin/memory/graph/jobs/retry', token, { jobIds: jobs.map((j) => j.id), userId: null })).status);
} else if (mode === 'down') {
  console.log('erase', (await call('DELETE', '/api/lari/memories', token)).status);
} else {
  console.log(JSON.stringify({ memories: (await call('GET', '/api/lari/memories', token)).json?.length, status: (await call('GET', '/api/admin/memory/graph/status', token)).json }));
}
