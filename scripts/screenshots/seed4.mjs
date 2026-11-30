// Stage 4: price overrides, harness-written rows (memories, graph, generation usage), runs and approval decisions.
 import { api as rawApi, API, tokenFor, DEMO } from './lib.mjs'; import { login } from './seed1.mjs';
const api = async (...a) => { try { return await rawApi(...a); } catch (e) { console.log('ERR', e.message.slice(0, 300)); return {}; } };
const sleep = (ms) => new Promise(r => setTimeout(r, ms));
const harness = async (path, body) => { const r = await fetch(API + '/harness/' + path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) }); if (!r.ok) console.log('ERR harness', path, r.status, (await r.text()).slice(0, 300)); };
const daysAgo = (d, h = 10) => { const x = new Date(); x.setUTCDate(x.getUTCDate() - d); x.setUTCHours(h, 0, 0, 0); return x.toISOString(); };

export async function seedPricing() {
  const t = await login(DEMO.login);
  const put = (body) => api('POST', '/api/admin/pricing/overrides', t, body);
  await put({ provider: 'openai', modelName: 'gpt-image-1', kind: 'image', currency: 'USD', note: 'Contract price for product photos.', prices: { per_image: 0.04 } });
  await put({ provider: 'elevenlabs', modelName: 'eleven_flash_v2_5', kind: 'speech', currency: 'USD', note: 'Volume discount for order voice messages.', prices: { per_1k_characters: 0.03 } });
  await put({ provider: 'local-echo', modelName: 'local-echo-1', kind: 'chat', currency: 'USD', note: 'Demonstration price: the offline test model has no table price.', prices: { per_1m_input_tokens: 0.5, per_1m_output_tokens: 1.5 } });
}

export async function seedHarnessRows() {
  const t = await login(DEMO.login);
  const users = Object.fromEntries((await api('GET', '/api/admin/users', t)).map(u => [u.userName, u.userId]));
  const agents = Object.fromEntries((await api('GET', '/api/admin/agents', t)).map(a => [a.name, a.id]));
  await harness('memories', { tenantId: 'default', items: [
    { userId: users['ben.carter'], content: 'Prefers to be contacted by e-mail and not by phone.', sessionId: 'seed-1', runId: 'seed-run-1', category: 'preference', importance: 4, agentId: agents['support-assistant'] },
    { userId: users['ben.carter'], content: 'Wears size 44 in hiking boots and prefers the wide version.', sessionId: 'seed-1', runId: 'seed-run-1', category: 'fact', importance: 3, agentId: agents['product-specialist'] },
    { userId: users['chloe.diaz'], content: 'Ordered the Ridge boots twice and returned one pair for a size change.', sessionId: 'seed-2', runId: 'seed-run-2', category: 'history', importance: 3, agentId: agents['returns-specialist'] },
    { userId: users['chloe.diaz'], content: 'Lives in Lisbon; standard delivery to her address takes 5 business days.', sessionId: 'seed-2', runId: 'seed-run-2', category: 'fact', importance: 2, agentId: agents['shipping-specialist'] },
    { userId: users['dev.patel'], content: 'Asked for invoices in English even though the shop language is German.', sessionId: 'seed-3', runId: 'seed-run-3', category: 'preference', importance: 4, agentId: agents['support-assistant'] },
    { userId: users['elena.rossi'], content: 'Corporate customer: orders over 500 EUR need a purchase order number.', sessionId: 'seed-4', runId: 'seed-run-4', category: 'fact', importance: 5, agentId: agents['support-assistant'] },
  ] });
  await harness('graph', { tenantId: 'default', title: 'Returns and refunds policy', fileName: 'returns-and-refunds.md', chunks: [
    { content: 'Customers may return unused items within 30 days of delivery. Return shipping is free in the European Union.', sectionPath: 'Returns and refunds policy', entities: [{ name: 'Returns', type: 'Policy' }, { name: 'European Union', type: 'Region' }, { name: 'Return shipping', type: 'Service' }] },
    { content: 'A refund is paid to the original payment method within five business days after the parcel reaches the warehouse.', sectionPath: 'Refunds', entities: [{ name: 'Refund', type: 'Service' }, { name: 'Warehouse', type: 'Location' }, { name: 'Returns', type: 'Policy' }] },
    { content: 'If an item arrives damaged, send a photo within 14 days. We replace the item or refund it in full.', sectionPath: 'Damaged items', entities: [{ name: 'Damaged items', type: 'Policy' }, { name: 'Refund', type: 'Service' }] } ] });
  await harness('graph', { tenantId: 'default', title: 'Shipping times and carriers', fileName: 'shipping-times.md', chunks: [
    { content: 'Orders placed before 14:00 on a business day ship the same day. Standard delivery takes 3 to 5 business days inside the European Union.', sectionPath: 'Shipping times', entities: [{ name: 'Standard delivery', type: 'Service' }, { name: 'European Union', type: 'Region' }] },
    { content: 'Parcels under 2 kg go by the postal service, heavier parcels by the express carrier.', sectionPath: 'Carriers', entities: [{ name: 'Postal service', type: 'Carrier' }, { name: 'Express carrier', type: 'Carrier' }, { name: 'Standard delivery', type: 'Service' }] },
    { content: 'Customs checks outside the European Union can add up to 5 business days.', sectionPath: 'Delays', entities: [{ name: 'Customs', type: 'Process' }, { name: 'European Union', type: 'Region' }, { name: 'Express carrier', type: 'Carrier' }] } ] });
  const g = (userName, agent, model, op, provider, units, unitCost, d) => ({ userId: users[userName], agentId: agents[agent], modelId: model, operation: op, provider, units, unitCost, currency: 'USD', timestamp: daysAgo(d) });
  await harness('generation', { tenantId: 'default', rows: [
    g(DEMO.login, 'catalog-writer', 'gpt-image-1', 'image:per_image', 'openai', 6, 0.04, 6), g(DEMO.login, 'catalog-writer', 'gpt-image-1', 'image:per_image', 'openai', 9, 0.04, 3),
    g('ben.carter', 'support-assistant', 'eleven_flash_v2_5', 'speech:per_1k_characters', 'elevenlabs', 12.4, 0.03, 4), g('chloe.diaz', 'support-assistant', 'eleven_flash_v2_5', 'speech:per_1k_characters', 'elevenlabs', 8.1, 0.03, 2),
    g(DEMO.login, 'catalog-writer', 'alibaba/wan-3.0/image-to-video', 'video:per_second', 'fal', 24, 0.05, 5), g(DEMO.login, 'catalog-writer', 'alibaba/wan-3.0/image-to-video', 'video:per_second', 'fal', 15, 0.05, 1),
  ] });
}

/** Runs of the shop's staff. Inline approvals stay pending, some background actions are decided so that History has content. */
export async function seedRuns() {
  const ada = await login(DEMO.login);
  const tools = await api('GET', '/api/admin/tools', ada);
  const T = (n) => tools.find(x => x.displayName === n).name;
  const start = async (user, agentName, input) => { const t = await tokenFor(user); const r = await api('POST', '/api/lari/runs', t, { agentName, input }); await sleep(1200); return { ...r, t }; };
  const runs = {};
  runs.refund1 = await start('chloe.diaz', 'returns-specialist', `My boots arrived damaged, please refund order NW-10482. tool:${T('issue_refund')} {"orderId":"NW-10482","amount":59.9,"reason":"Boots arrived damaged"}`);
  runs.refund2 = await start('dev.patel', 'returns-specialist', `I ordered the wrong size, refund NW-10517 please. tool:${T('issue_refund')} {"orderId":"NW-10517","amount":24,"reason":"Wrong size, parcel unopened"}`);
  runs.refund3 = await start('elena.rossi', 'returns-specialist', `Refund the duplicate charge on NW-10399. tool:${T('issue_refund')} {"orderId":"NW-10399","amount":18.5,"reason":"Duplicate charge"}`);
  runs.refund4 = await start('ben.carter', 'returns-specialist', `Refund order NW-10301 completely. tool:${T('issue_refund')} {"orderId":"NW-10301","amount":240,"reason":"Customer changed their mind after 45 days"}`);
  runs.ship1 = await start('ben.carter', 'shipping-specialist', `Send the tracking e-mail for NW-10533. tool:${T('send_shipping_notice')} {"orderId":"NW-10533","trackingNumber":"1Z-NW-884201"}`);
  runs.ship2 = await start('elena.rossi', 'shipping-specialist', `Please resend the shipping notice for NW-10541. tool:${T('send_shipping_notice')} {"orderId":"NW-10541","trackingNumber":"1Z-NW-884377"}`);
  runs.ship3 = await start('chloe.diaz', 'shipping-specialist', `Send the shipping notice for NW-10479. tool:${T('send_shipping_notice')} {"orderId":"NW-10479","trackingNumber":"1Z-NW-883950"}`);
  runs.ship4 = await start('dev.patel', 'shipping-specialist', `Send the shipping notice for NW-10455. tool:${T('send_shipping_notice')} {"orderId":"NW-10455","trackingNumber":"1Z-NW-883610"}`);
  runs.ship5 = await start('ben.carter', 'shipping-specialist', `Notice for NW-10388 please. tool:${T('send_shipping_notice')} {"orderId":"NW-10388","trackingNumber":"1Z-NW-883002"}`);
  // plain runs for the history: order lookup, a plain question and a delegation
  runs.plain2 = await start('chloe.diaz', 'support-assistant', 'How long does standard delivery take to Lisbon?');
  await sleep(2500);
  // decide the earlier ones: refund3 approved, refund4 denied (inline); ship3 approved, ship4 denied, ship5 approved then failing? (stub answers OK)
  const decideInline = async (run, action, body) => { const ev = await api('GET', `/api/lari/runs/${run.runId}/events?afterSequence=0`, ada); const call = ev.find(e => e.type === 'ApprovalRequested'); if (!call) return console.log('no approval event for', run.runId); const id = call.data?.toolCallId ?? call.data?.id ?? call.data?.callId; return api('POST', `/api/lari/runs/${run.runId}/approvals/${id}/${action}`, ada, body); };
  const bg = await api('GET', '/api/lari/approvals/background', ada);
  const byRun = (run) => (bg.items ?? []).find(i => i.runId === run.runId);
  const sessions = { };
  return { runs, bg: (bg.items ?? []).map(i => i.id + ' ' + i.status + ' ' + i.runId), decideInline, byRun };
}
if (process.argv[1].endsWith('seed4.mjs')) { await seedPricing(); await seedHarnessRows(); const r = await seedRuns(); console.log(r.bg); }
