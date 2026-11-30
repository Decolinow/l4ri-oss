// A few minutes of realistic traffic for the Grafana pictures on a live stack: node live-traffic.mjs [minutes]   (default 8)
// The dashboards show rates, latencies and ratios, so an idle stack draws empty panels ("No data", 0.0 %). This script asks the demo agents ordinary questions through the
// API for the given time, three at a time: documentation questions (knowledge search with the Anthropic and Google Gemini agents; the OpenRouter agent is left out, a stack without credit there would only draw errors), memory questions (save_memory and
// search_memory for the signed-in administrator), a few direct knowledge searches and a short chat with the default agent. Every call is a real model call with the inexpensive
// models of the agents. Memories that the run saves belong to the administrator: `node live-memories.mjs down` erases them again (retake.mjs --live-data does that).
// Two more kinds of traffic make the retrieval panels real: the tenant ranking policy is switched to "Rerank with a model" for the length of the traffic (the memory searches then report applied or skipped
// outcomes, and the automatic recall at the run start reports too; the policy is put back at the end) and, at the end, a short phase of searches that legitimately find nothing (an off-topic question against a knowledge collection that has a relevance floor,
// and memory questions under a memory relevance floor; both settings are restored). Nothing is faked: the host counts these searches as it would for any user.
// Afterwards wait about two minutes (the Prometheus scrape and rule intervals) before the Grafana scenes are taken; the scenes use the last 30 minutes, so run this shortly before them and keep the window free of restarts and failed provider runs.
// Needs LARI_API and LARI_ADMIN_USER / LARI_ADMIN_PASSWORD (or LARI_TEST_USER / LARI_TEST_PASSWORD).
const API = process.env.LARI_API || 'http://localhost:8080';
const USER = process.env.LARI_ADMIN_USER || process.env.LARI_TEST_USER, PASSWORD = process.env.LARI_ADMIN_PASSWORD || process.env.LARI_TEST_PASSWORD;
if (!USER || !PASSWORD) throw new Error('Set LARI_ADMIN_USER and LARI_ADMIN_PASSWORD (see scripts/screenshots/README.md).');
const minutes = Number(process.argv[2] || 8);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
async function call(method, url, token, body) {
  const res = await fetch(API + url, { method, headers: { 'content-type': 'application/json', ...(token ? { authorization: 'Bearer ' + token } : {}) }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text(); let json; try { json = JSON.parse(text); } catch { json = text; }
  return { status: res.status, ok: res.ok, json };
}
const token = (await call('POST', '/api/auth/login', null, { tenantId: 'default', userName: USER, password: PASSWORD })).json.accessToken;
const agents = (await call('GET', '/api/lari/agents', token)).json.map((a) => a.name);
const has = (name) => agents.includes(name);
const DOCS = ['Which port does the Qdrant module use for gRPC?', 'What does the host do with a chat message that is longer than the limit?', 'How do I add a price override for a model?', 'Which configuration key sets the number of dimensions of the embeddings?', 'What happens to a run that needs a tool approval?', 'How are memories ranked when several strategies are on?', 'Where does the usage export write its Parquet files?', 'What is the difference between an access profile and a role?', 'How do I back up the MongoDB database of the local stack?', 'What does the graph extraction of a memory store?'];
const MEMORY = ['Please remember for later: my favourite tea is lapsang souchong and I drink it every afternoon.', 'What is my favourite tea? Search your memory first.', 'Please remember that my team meets on Thursdays at ten in the Porto Alegre office.', 'When does my team meet? Search your memory first.', 'Please remember that I prefer short written summaries to long meetings.', 'How do I prefer to receive updates? Search your memory first.'];
const CHAT = ['Give me three tips to write a clear release note.', 'Summarise in two sentences what a vector database is for.', 'Draft a polite two-line reply to a customer who asks when his order will ship.'];
const docsAgents = ['lari-demo-docs-assistant', 'lari-demo-docs-assistant-anthropic', 'lari-demo-docs-assistant-google-gemini'].filter(has);
const pick = (list, i) => list[i % list.length];
// each kind walks its own list, so that the same question is not asked again before the list is used up (the agents are rotated against it)
const next = { docs: 0, memory: 0, chat: 0 };
const jobs = [];
for (let i = 0; i < 200; i++) {
  const kind = i % 6;
  if (kind <= 2 && docsAgents.length) { const n = next.docs++; jobs.push({ agent: pick(docsAgents, n + Math.floor(n / DOCS.length)), text: pick(DOCS, n) }); }
  else if (kind === 3 && has('lari-demo-docs-assistant')) jobs.push({ agent: 'lari-demo-docs-assistant', text: pick(MEMORY, next.memory++) });
  else if (kind === 4 && has('lari-demo-minimal')) jobs.push({ agent: 'lari-demo-minimal', text: pick(CHAT, next.chat++) });
  else jobs.push({ agent: 'DefaultAgent', text: pick(CHAT, next.chat++ + 1) });
}
// the ranking policy of the tenant: rerank on for the traffic, the previous policy back at the end
const policyBody = (p, over) => JSON.stringify({ strategy: p.strategy, topKPerBackend: p.topKPerBackend, finalTopK: p.finalTopK, minScore: p.minScore, recencyHalfLifeHours: p.recencyHalfLifeHours, importanceWeight: p.importanceWeight, tierWeights: p.tierWeights, rrfK: p.rrfK, enableCrossEncoderRerank: p.enableCrossEncoderRerank, rerankModelId: p.rerankModelId, rerankCandidates: p.rerankCandidates, autoInjectIntoContext: p.autoInjectIntoContext, autoInjectTokenBudget: p.autoInjectTokenBudget, autoInjectUsePreviousMessage: p.autoInjectUsePreviousMessage, ...over });
const policy0 = (await call('GET', '/api/admin/memory/ranking-policy', token)).json;
const rerankClient = (policy0.rerankClients || []).find((c) => c !== 'local-echo' && c !== 'openrouter');
// the demo agents bind a named memory search template, which takes the place of the tenant policy for them: it gets the same settings
const templates0 = (await call('GET', '/api/admin/memory/policies', token)).json;
const putPolicy = async (over) => {
  await call('PUT', '/api/admin/memory/ranking-policy', token, JSON.parse(policyBody(policy0, over)));
  for (const t of Array.isArray(templates0) ? templates0 : []) await call('PUT', `/api/admin/memory/policies/${t.id}`, token, { name: t.name, description: t.description, config: { ...t.config, ...over } });
};
const restore = async () => {
  await call('PUT', '/api/admin/memory/ranking-policy', token, JSON.parse(policyBody(policy0, {})));
  for (const t of Array.isArray(templates0) ? templates0 : []) await call('PUT', `/api/admin/memory/policies/${t.id}`, token, { name: t.name, description: t.description, config: t.config });
};
let collections, docs, ranking, putRanking; const noteIds = []; let ran = 0, failed = 0;
try { // whatever happens, the settings and the notes are put back in the finally block
if (rerankClient) await putPolicy({ enableCrossEncoderRerank: true, rerankModelId: rerankClient, autoInjectIntoContext: true });
collections = (await call('GET', '/api/admin/rag/collections', token)).json;
docs = Array.isArray(collections) ? collections.find((c) => /docs$/.test(c.name)) : null;
// three short notes are ingested into the documentation collection (real embeddings, so that the ingestion panels draw) and deleted again at the end
const NOTES = [['Release checklist', 'Before a release: run the full test round, regenerate the gallery, review the changelog and tag the version.'], ['Backup reminder', 'The local stack writes a MongoDB dump every night; copy the dump folder off the machine once a week.'], ['Support hours', 'The support desk answers on weekdays from nine to six; urgent billing problems go to the escalation desk.']];
if (docs) for (const [title, content] of NOTES) { const r = await call('POST', `/api/admin/rag/collections/${docs.id}/documents`, token, { title, description: '', tags: ['traffic-note'], importance: 3, fileName: title.toLowerCase().replace(/ /g, '-') + '.md', contentType: 'text/markdown', content }); if (r.ok && r.json?.id) noteIds.push(r.json.id); await sleep(4000); }
const end = Date.now() + minutes * 60_000;
const worker = async (w) => {
  while (Date.now() < end) {
    const job = jobs.shift(); if (!job) return;
    const started = await call('POST', '/api/lari/runs', token, { input: job.text, agentName: job.agent });
    if (!started.ok) { failed++; await sleep(3000); continue; }
    let done = false;
    for (let i = 0; i < 120 && !done; i++) { const ev = await call('GET', `/api/lari/runs/${started.json.runId}/events?afterSequence=0`, token); done = Array.isArray(ev.json) && ev.json.some((e) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(e.type)); if (!done) await sleep(1000); }
    ran++;
    if (docs && w === 0) await call('POST', `/api/admin/rag/collections/${docs.id}/search`, token, { query: pick(DOCS, ran + 3), limit: 5 });
    await sleep(8000 + Math.floor(Math.random() * 12000));
  }
};
await Promise.all([worker(0), worker(1), worker(2)]);
// searches that find nothing, with a relevance floor that is restored afterwards
const OFF_TOPIC = ['recipe for sourdough bread with rye flour', 'who won the football world cup in 1998', 'how tall is the Eiffel tower', 'best hiking trails in Patagonia', 'translate good morning into Japanese'];
ranking = Array.isArray(collections) ? collections.find((c) => /ranking$/.test(c.name)) : null;
if (ranking?.hybridConfig) {
  const put = putRanking = (hy) => call('PUT', `/api/admin/rag/collections/${ranking.id}`, token, { name: ranking.name, description: ranking.description, embeddingDimensions: ranking.embeddingDimensions, isEnabled: ranking.isEnabled, hybridSearch: hy, queryLogEnabled: ranking.queryLogEnabled, embeddingModuleName: ranking.embeddingModuleName, embeddingModel: ranking.embeddingModel });
  await put({ ...ranking.hybridConfig, minScore: 0.7 });
  for (const q of OFF_TOPIC) { await call('POST', `/api/admin/rag/collections/${ranking.id}/search`, token, { query: q, limit: 5 }); await sleep(1500); }
  await put(ranking.hybridConfig);
}
if (rerankClient) {
  await putPolicy({ minScore: 0.75 });
  for (const q of OFF_TOPIC.slice(0, 3)) {
    const started = await call('POST', '/api/lari/runs', token, { input: `Search your memory for what I told you about: ${q}. If you find nothing, say so.`, agentName: has('lari-demo-docs-assistant') ? 'lari-demo-docs-assistant' : 'DefaultAgent' });
    for (let i = 0; started.ok && i < 90; i++) { const ev = await call('GET', `/api/lari/runs/${started.json.runId}/events?afterSequence=0`, token); if (Array.isArray(ev.json) && ev.json.some((e) => ['RunCompleted', 'RunFailed', 'RunCancelled'].includes(e.type))) break; await sleep(1000); }
  }
}
} finally {
  if (ranking?.hybridConfig && putRanking) await putRanking(ranking.hybridConfig);
  await restore();
  for (const id of noteIds) await call('DELETE', `/api/admin/rag/documents/${id}`, token);
}
console.log(`traffic done: ${ran} runs started, ${failed} refused; wait two minutes for the scrape before taking Grafana pictures`);
