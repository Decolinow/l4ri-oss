// Unit tests of the base-data seed engine of the real-world validation (scripts/real-tests/lib/fixtures.mjs): the pure parts (hash,
// where the hash is stored, the plan) and the engine against an in-memory fake of the admin API: a first seed creates everything, a
// second one writes nothing, a changed definition is updated in place, a changed or failed document is uploaded again and an
// unchanged one costs nothing. No host, no network, no provider.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Fixtures } from '../real-tests/lib/fixtures.mjs';
import {
  descriptionWithHash, documentHash, hashFromDescription, hashFromTags, hashOf, planAction, planDocuments, stableStringify, tagsWithHash
} from '../real-tests/lib/fixture-core.mjs';

// ---- the pure parts ---------------------------------------------------------------------------------------------------------

test('the hash does not depend on the order of the keys and changes with any value', () => {
  assert.equal(hashOf({ a: 1, b: { c: [1, 2], d: 'x' } }), hashOf({ b: { d: 'x', c: [1, 2] }, a: 1 }));
  assert.notEqual(hashOf({ a: 1 }), hashOf({ a: 2 }));
  assert.notEqual(hashOf({ a: [1, 2] }), hashOf({ a: [2, 1] }));
  assert.match(hashOf({ a: 1 }), /^[0-9a-f]{12}$/);
  assert.equal(stableStringify({ b: undefined, a: 1 }), '{"a":1}');
});

test('the hash of a document covers the content and the chunking settings', () => {
  assert.equal(documentHash('text', { strategy: 'default' }), documentHash('text', { strategy: 'default' }));
  assert.notEqual(documentHash('text', { strategy: 'default' }), documentHash('text2', { strategy: 'default' }));
  assert.notEqual(documentHash('text', { strategy: 'default' }), documentHash('text', { strategy: 'semantic' }));
});

test('the hash is stored as a tag or at the end of a description and read back', () => {
  const tags = tagsWithHash(['lari-demo', 'fixture:000000000000'], 'abcdef012345');
  assert.deepEqual(tags, ['lari-demo', 'fixture:abcdef012345']);
  assert.equal(hashFromTags(tags), 'abcdef012345');
  assert.equal(hashFromTags(['x']), null);
  const description = descriptionWithHash('A tool. [fixture:111111111111]', 'abcdef012345');
  assert.equal(description, 'A tool. [fixture:abcdef012345]');
  assert.equal(hashFromDescription(description), 'abcdef012345');
  assert.equal(hashFromDescription('no marker'), null);
});

test('planAction: create when missing, update when the hash differs, unchanged when equal', () => {
  assert.equal(planAction(false, null, 'a'), 'create');
  assert.equal(planAction(true, 'a', 'a'), 'unchanged');
  assert.equal(planAction(true, 'b', 'a'), 'update');
  assert.equal(planAction(true, null, 'a'), 'update');
});

test('planDocuments uploads missing, replaces changed or failed, leaves the rest and reports extras', () => {
  const desired = [{ title: 'a.md', hash: '1' }, { title: 'b.md', hash: '2' }, { title: 'c.md', hash: '3' }, { title: 'd.md', hash: '4' }];
  const live = [
    { id: 'A', title: 'a.md', status: 'Ready', hash: '1' },
    { id: 'B', title: 'b.md', status: 'Ready', hash: 'old' },
    { id: 'C', title: 'c.md', status: 'Failed', hash: '3' },
    { id: 'X', title: 'x.md', status: 'Ready', hash: '9' }
  ];
  const plan = planDocuments(desired, live);
  assert.deepEqual(plan.unchanged.map((doc) => doc.title), ['a.md']);
  assert.deepEqual(plan.replace.map((doc) => [doc.title, doc.reason]), [['b.md', 'changed'], ['c.md', 'failed']]);
  assert.deepEqual(plan.upload.map((doc) => doc.title), ['d.md']);
  assert.deepEqual(plan.extra.map((doc) => doc.title), ['x.md']);
  // a document that is still processing and has the right hash is not uploaded again
  assert.equal(planDocuments([{ title: 'a.md', hash: '1' }], [{ id: 'A', title: 'a.md', status: 'Processing', hash: '1' }]).unchanged.length, 1);
});

// ---- the engine against a fake of the admin API ----------------------------------------------------------------------------------

/** An in-memory stand-in for the routes the engine uses. Counts the writes (anything that is not a GET). */
class FakeHost {
  constructor() {
    this.stores = { agents: [], 'integrations/api-tools': [], 'integrations/mcp-servers': [], budgets: [], skills: [], prompts: [], 'memory/policies': [], 'rag/collections': [] };
    this.documents = new Map();
    this.writes = 0;
    this.uploads = 0;
    this.next = 1;
    this.url = 'http://fake';
    this.tenant = 'default';
  }

  id() {
    return `00000000-0000-7000-8000-${String(this.next++).padStart(12, '0')}`;
  }

  async get(path) {
    return this.request('GET', path, {});
  }

  async post(path, body, options) {
    return this.request('POST', path, { ...options, body });
  }

  async put(path, body, options) {
    return this.request('PUT', path, { ...options, body });
  }

  async del(path, options) {
    return this.request('DELETE', path, options ?? {});
  }

  reply(status, json) {
    return { status, ok: status >= 200 && status < 300, json, text: JSON.stringify(json ?? '') };
  }

  async request(method, path, options = {}) {
    if (method !== 'GET') this.writes++;
    const route = path.replace(/^\/api\/admin\//, '').split('?')[0];
    const parts = route.split('/');
    // documents of a collection
    let m = /^rag\/collections\/([^/]+)\/documents(\/upload)?$/.exec(route);
    if (m) {
      const docs = this.documents.get(m[1]) ?? [];
      if (method === 'GET') return this.reply(200, docs);
      const collection = this.stores['rag/collections'].find((item) => item.id === m[1]);
      if (collection.embeddingDimensions === 7) return this.reply(400, { message: 'The embedding returned 1536 dimensions but the collection expects 7.' });
      this.uploads++;
      const form = options.form;
      const title = form.get('Title');
      const tags = String(form.get('Tags') ?? '').split(',').filter(Boolean);
      // Like the server: one document per content in a collection. The same content answers 409 rag_document_duplicate, or with
      // replace=true updates that document in place (200, replaced). A changed content is a NEW document: the title is not a key.
      const contentHash = await form.get('File').text();
      const same = docs.find((doc) => doc.contentHash === contentHash);
      if (same) {
        if (!path.includes('replace=true')) return this.reply(409, { code: 'rag_document_duplicate', existingDocumentId: same.id });
        Object.assign(same, { title, tags, status: 'Ready' });
        return this.reply(200, { ...same, replaced: true });
      }
      const doc = { id: this.id(), title, tags, status: 'Ready', chunkCount: 3, duplicate: false, contentHash };
      this.documents.get(m[1])?.push(doc) ?? this.documents.set(m[1], [doc]);
      return this.reply(201, doc);
    }
    m = /^rag\/documents\/([^/]+)$/.exec(route);
    if (m && method === 'DELETE') {
      for (const [key, docs] of this.documents) this.documents.set(key, docs.filter((doc) => doc.id !== m[1]));
      return this.reply(204);
    }
    if (route === 'tenants') return this.reply(200, []);
    // discovery of an MCP server
    m = /^integrations\/mcp-servers\/([^/]+)\/discover$/.exec(route);
    if (m) {
      const server = this.stores['integrations/mcp-servers'].find((item) => item.id === m[1]);
      server.tools = [{ sourceName: 'microsoft_docs_search', exposedName: `mcp_${server.name}_docs`, isEnabled: false, risk: 'Privileged', requiresApproval: true, annotation: null }];
      return this.reply(200, server);
    }
    m = /^integrations\/mcp-servers\/([^/]+)\/tools\/([^/]+)$/.exec(route);
    if (m && method === 'PUT') {
      const server = this.stores['integrations/mcp-servers'].find((item) => item.id === m[1]);
      Object.assign(server.tools.find((tool) => tool.exposedName === decodeURIComponent(m[2])), options.body);
      return this.reply(200, server);
    }
    const store = this.stores[parts.slice(0, parts[0] === 'integrations' || parts[0] === 'rag' || parts[0] === 'memory' ? 2 : 1).join('/')];
    if (!store) return this.reply(404, { message: `no route ${method} ${path}` });
    const keyed = ['skills', 'prompts'].includes(parts[0]);
    const idPart = parts[0] === 'integrations' || parts[0] === 'rag' || parts[0] === 'memory' ? parts[2] : parts[1];
    if (method === 'GET') return this.reply(200, store);
    if (method === 'POST') {
      const body = options.body;
      const item = { ...body, id: keyed ? body.key : this.id(), versionId: this.id(), version: 1 };
      if (parts[0] === 'integrations' && parts[1] === 'api-tools') item.exposedName = `api_${body.name}_${item.id.slice(-6)}`;
      if (parts[0] === 'rag') { item.vectorStoreName = `vs-${item.id.slice(-6)}`; item.hybridConfig = body.hybridSearch; }
      store.push(item);
      return this.reply(201, item);
    }
    const index = store.findIndex((item) => String(item.id) === decodeURIComponent(idPart ?? '') || item.key === decodeURIComponent(idPart ?? ''));
    if (index < 0) return this.reply(404, {});
    if (method === 'PUT') {
      store[index] = { ...store[index], ...options.body, versionId: this.id(), version: (store[index].version ?? 1) + 1 };
      if (parts[0] === 'rag') store[index].hybridConfig = options.body.hybridSearch;
      return this.reply(200, store[index]);
    }
    store.splice(index, 1);
    return this.reply(204);
  }
}

function makeCtx(host, { model = 'claude-haiku-5-5', providers } = {}) {
  const list = providers ?? [
    { name: 'anthropic', displayName: 'Anthropic', enabled: true, configured: true, missing: [], embedCapable: false, defaultModelId: 'claude-haiku-5-5' },
    { name: 'openrouter', displayName: 'OpenRouter', enabled: true, configured: true, missing: [], embedCapable: true, defaultModelId: 'google/gemini-3.5-flash-lite' },
    { name: 'google-gemini', displayName: 'Google Gemini', enabled: true, configured: false, missing: ['ApiKey'], embedCapable: true, defaultModelId: null }
  ];
  const provider = list.find((entry) => entry.name === 'anthropic');
  return { client: host, args: {}, providers: list, provider, model, offline: false, probeCache: new Map(), name: (suffix) => `rt-x-${suffix}` };
}

const statuses = (results) => Object.fromEntries(results.map((result) => [result.key, result.status]));

test('a first seed creates the base data, skipping what needs a provider that is not configured', async () => {
  const host = new FakeHost();
  const fx = new Fixtures(makeCtx(host));
  const results = await fx.ensureMany(fx.keys());
  const status = statuses(results);
  for (const key of ['collection:docs', 'documents:docs', 'prompt:desk-facts', 'skill:escalation-protocol', 'memory-policy:docs', 'tool:weather', 'tool:echo-approval', 'tool:echo-background', 'mcp:learn', 'agent:docs-assistant', 'agent:ops-assistant', 'agent:triage', 'agent:analyst', 'agent:extractor', 'agent:minimal', 'agent:docs-assistant-anthropic', 'agent:docs-assistant-openrouter']) {
    assert.equal(status[key], 'created', key);
  }
  assert.equal(status['agent:docs-assistant-google-gemini'], 'skipped');
  assert.match(results.find((result) => result.key === 'agent:docs-assistant-google-gemini').reason, /not configured/);
  // the objects carry their hash where the API allows it
  const ops = host.stores.agents.find((agent) => agent.name === 'lari-demo-ops-assistant');
  assert.ok(hashFromTags(ops.tags), 'the agent has a fixture tag');
  assert.ok(ops.toolNames.some((name) => name.startsWith('api_lari_demo_weather')), 'the agent uses the exposed name of the tool');
  assert.ok(ops.toolNames.some((name) => name.startsWith('mcp_')), 'the agent uses the reviewed MCP tool');
  const tool = host.stores['integrations/api-tools'].find((item) => item.name === 'lari_demo_weather');
  assert.equal(hashFromDescription(tool.description), null, 'the description the model reads carries no marker');
  assert.deepEqual(host.stores['rag/collections'].map((item) => item.name).sort(), ['lari-demo-docs', 'lari-demo-ranking'], 'the base collections exist and the size probe collection was deleted at once');
  assert.ok(host.uploads > 5);
  // the ranking corpus: seven tiny documents, each uploaded with its own importance (an upload field) and its own tag
  const ranking = host.stores['rag/collections'].find((item) => item.name === 'lari-demo-ranking');
  const rankingDocs = host.documents.get(ranking.id) ?? [];
  assert.equal(rankingDocs.length, 7);
  assert.ok(rankingDocs.every((doc) => doc.tags.includes('ranking') && hashFromTags(doc.tags)), 'every ranking document carries the ranking tag and its hash');
  assert.deepEqual(ranking.hybridSearch, { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: null });
});

test('the ranking documents are hashed with their importance, so a changed importance uploads the document again', async () => {
  const host = new FakeHost();
  const first = new Fixtures(makeCtx(host));
  await first.ensureMany(['documents:ranking']);
  const uploadsAfterFirst = host.uploads;
  assert.equal(uploadsAfterFirst, 7);
  const again = new Fixtures(makeCtx(host));
  await again.ensureMany(['documents:ranking']);
  assert.equal(host.uploads, uploadsAfterFirst, 'an unchanged corpus uploads nothing');
  assert.equal(again.writes, 0);
  assert.notEqual(documentHash('same text', { strategy: 'default', importance: 5 }), documentHash('same text', { strategy: 'default', importance: 1 }));
});

test('a second seed writes nothing and a third with one changed definition updates only what changed', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(new Fixtures(makeCtx(host)).keys());
  const afterFirst = { writes: host.writes, uploads: host.uploads };

  const again = new Fixtures(makeCtx(host));
  const results = await again.ensureMany(again.keys());
  assert.deepEqual([...new Set(results.filter((result) => result.status !== 'skipped').map((result) => result.status))], ['unchanged']);
  assert.equal(again.writes, 0, 'the engine made no write');
  assert.equal(host.writes, afterFirst.writes, 'the host saw no write');
  assert.equal(host.uploads, afterFirst.uploads, 'no document was uploaded');

  // another model: every agent is updated in place (same id, new version), nothing else is touched
  const idsBefore = Object.fromEntries(host.stores.agents.map((agent) => [agent.name, agent.id]));
  const changed = new Fixtures(makeCtx(host, { model: 'claude-sonnet-5-5' }));
  const updated = await changed.ensureMany(changed.keys());
  const status = statuses(updated);
  assert.equal(status['agent:docs-assistant'], 'updated');
  assert.equal(status['agent:ops-assistant'], 'updated');
  assert.equal(status['agent:docs-assistant-anthropic'], 'unchanged', 'a per-provider agent follows the default model of its provider');
  assert.equal(status['collection:docs'], 'unchanged');
  assert.equal(status['documents:docs'], 'unchanged');
  assert.equal(status['tool:weather'], 'unchanged');
  assert.equal(status['mcp:learn'], 'unchanged');
  assert.equal(host.uploads, afterFirst.uploads);
  const docsAgent = host.stores.agents.find((agent) => agent.name === 'lari-demo-docs-assistant');
  assert.equal(docsAgent.id, idsBefore['lari-demo-docs-assistant'], 'updated in place, not recreated');
  assert.equal(docsAgent.modelId, 'claude-sonnet-5-5');
});

test('a changed definition of a tool is updated in place and the agent that carries it is not recreated', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(new Fixtures(makeCtx(host)).keys());
  const tool = host.stores['integrations/api-tools'].find((item) => item.name === 'lari_demo_echo_approval');
  tool.endpointTemplate = 'https://elsewhere.example/get?marker=x';
  const fx = new Fixtures(makeCtx(host));
  const results = await fx.ensureMany(fx.keys());
  assert.equal(statuses(results)['tool:echo-approval'], 'updated');
  assert.equal(host.stores['integrations/api-tools'].find((item) => item.name === 'lari_demo_echo_approval').endpointTemplate.includes('postman-echo'), true);
  assert.equal(fx.writes, 1, 'one write: the tool');
});

test('documents: a changed or failed one is uploaded again, an unchanged one costs nothing, a missing one is uploaded', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(['documents:docs']);
  const collectionId = host.stores['rag/collections'][0].id;
  const docs = host.documents.get(collectionId);
  const total = docs.length;
  assert.ok(total > 5);
  assert.ok(docs.every((doc) => hashFromTags(doc.tags) && doc.tags.includes('corpus')));
  const uploadsBefore = host.uploads;
  docs[0].tags = docs[0].tags.map((tag) => (tag.startsWith('fixture:') ? 'fixture:000000000000' : tag)); // changed content
  docs[1].status = 'Failed'; // failed indexing
  host.documents.set(collectionId, docs.filter((doc) => doc !== docs[2])); // missing
  const fx = new Fixtures(makeCtx(host));
  const [collection, documents] = await fx.ensureMany(['collection:docs', 'documents:docs']);
  assert.equal(collection.status, 'unchanged');
  assert.equal(documents.status, 'updated');
  assert.deepEqual({ uploaded: documents.live.counts.uploaded, replaced: documents.live.counts.replaced }, { uploaded: 1, replaced: 2 });
  assert.equal(host.uploads - uploadsBefore, 3, 'only the three documents were uploaded');
  assert.equal(host.documents.get(collectionId).length, total);
});

test('documents: a changed file replaces the older copy of its title (the server keys by content), and old duplicates are cleaned', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(['documents:docs']);
  const collectionId = host.stores['rag/collections'][0].id;
  const docs = host.documents.get(collectionId);
  const total = docs.length;
  const titles = () => host.documents.get(collectionId).map((doc) => doc.title);
  // a changed corpus file: the stored content and the hash tag are the old ones
  docs[0].contentHash = 'old content';
  docs[0].tags = docs[0].tags.map((tag) => (tag.startsWith('fixture:') ? 'fixture:000000000000' : tag));
  // a copy of an older content left by an earlier run next to an unchanged document
  host.documents.get(collectionId).push({ id: 'leftover', title: docs[3].title, tags: ['corpus', 'fixture:111111111111'], status: 'Ready', chunkCount: 3, contentHash: 'leftover content' });
  const fx = new Fixtures(makeCtx(host));
  const [, documents] = await fx.ensureMany(['collection:docs', 'documents:docs']);
  assert.equal(documents.status, 'updated');
  assert.equal(documents.live.counts.duplicatesRemoved, 2, 'the old copy of the changed file and the leftover copy were deleted');
  assert.equal(titles().length, total, 'one document per corpus file');
  assert.equal(new Set(titles()).size, total, 'no title is registered twice');
  assert.ok(!host.documents.get(collectionId).some((doc) => doc.id === 'leftover' || doc.contentHash === 'old content'));
  // the second run has nothing left to do
  const uploads = host.uploads;
  const again = await new Fixtures(makeCtx(host)).ensureMany(['documents:docs']);
  assert.equal(again[0].status, 'unchanged');
  assert.equal(host.uploads, uploads);
});

test('without an embedding provider the collection shell is registered and the documents are skipped', async () => {
  const host = new FakeHost();
  const providers = [
    { name: 'anthropic', displayName: 'Anthropic', enabled: true, configured: false, missing: ['ApiKey'], embedCapable: false, defaultModelId: 'claude-haiku-5-5' },
    { name: 'openrouter', displayName: 'OpenRouter', enabled: true, configured: false, missing: ['ApiKey'], embedCapable: true, defaultModelId: 'google/gemini-3.5-flash-lite' }
  ];
  const ctx = makeCtx(host, { providers });
  ctx.provider = null;
  ctx.model = null;
  const fx = new Fixtures(ctx);
  const results = await fx.ensureMany(['agent:docs-assistant', 'documents:docs']);
  const status = statuses([...fx.results.values()]);
  assert.equal(status['collection:docs'], 'created');
  assert.equal(status['agent:docs-assistant'], 'created', 'the control plane is registered on the provisional provider');
  assert.equal(results.at(-1).status, 'skipped');
  assert.equal(results.at(-1).cause, 'provider');
  assert.equal(host.uploads, 0);
  assert.equal(host.stores['rag/collections'][0].embeddingDimensions, 1536);
});

test('--reset-fixtures deletes the lari-demo objects (and only those) and the next ensure registers them again', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(['agent:triage']);
  host.stores.agents.push({ id: 'keep-me', name: 'SomeoneElsesAgent', tags: [] });
  const fx = new Fixtures(makeCtx(host));
  const removed = await fx.reset();
  assert.ok(removed.length >= 8);
  assert.deepEqual(host.stores.agents.map((agent) => agent.name), ['SomeoneElsesAgent']);
  assert.equal(host.stores['rag/collections'].length, 0);
  assert.equal(host.stores['integrations/api-tools'].length, 0);
  const results = await fx.ensureMany(['agent:triage']);
  assert.equal(results[0].status, 'created');
});

test('--no-seed reports a missing object and registers nothing', async () => {
  const host = new FakeHost();
  const fx = new Fixtures(makeCtx(host), { mode: 'no-seed' });
  const result = await fx.ensure('agent:minimal');
  assert.equal(result.status, 'missing');
  assert.match(result.reason, /--seed/);
  assert.equal(host.writes, 0);
});

test('a run flag that picks another embedding module does not rebuild the registered collection', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(['documents:docs']);
  const uploads = host.uploads;
  const writes = host.writes;
  const providers = makeCtx(host).providers.map((p) => (p.name === 'openrouter' ? { ...p, configured: false } : { ...p, embedCapable: p.name === 'google-gemini' ? true : p.embedCapable, configured: p.name === 'google-gemini' ? true : p.configured }));
  const fx = new Fixtures(makeCtx(host, { providers }));
  const collection = await fx.ensure('collection:docs');
  assert.equal(collection.status, 'unchanged');
  assert.equal(collection.stale, true);
  assert.match(collection.reason, /--reset-fixtures/);
  assert.equal(host.writes, writes);
  assert.equal(host.uploads, uploads);
});

test('hybrid settings left changed by a killed scenario are put back (no probe, same size)', async () => {
  const host = new FakeHost();
  await new Fixtures(makeCtx(host)).ensureMany(['collection:docs']);
  const collection = host.stores['rag/collections'][0];
  collection.hybridConfig = { ...collection.hybridConfig, minScore: 0.99 };
  const fx = new Fixtures(makeCtx(host));
  const result = await fx.ensure('collection:docs');
  assert.equal(result.status, 'updated');
  assert.equal(host.stores['rag/collections'][0].hybridConfig.minScore, null);
  assert.equal(host.stores['rag/collections'].length, 1);
  assert.equal(host.stores['rag/collections'][0].embeddingDimensions, 1536);
});

test('the demo budgets are registered once by their exact definition and a second seed writes nothing', async () => {
  const host = new FakeHost();
  const first = new Fixtures(makeCtx(host));
  const results = await first.ensureMany(['budget:tenant-tokens', 'budget:spend-cap', 'budget:docs-assistant-tokens', 'budget:ops-assistant-cost', 'budget:user2-tokens']);
  assert.deepEqual(results.map((r) => r.status), ['created', 'created', 'created', 'created', 'skipped'], 'the user budget needs the second user');
  assert.equal(host.stores.budgets.length, 4);
  assert.deepEqual(host.stores.budgets.filter((b) => !b.agentId).map((b) => [b.limitType, b.limit, b.period, b.alertThreshold]), [['Tokens', 50000000, 'Monthly', 0.8], ['Currency', 5, 'Lifetime', 0.8]]);
  assert.equal(host.stores.budgets.find((b) => b.limit === 5000000).maxTokensTotal, 5000000);
  const writes = host.writes;
  const again = new Fixtures(makeCtx(host));
  // the owner raised the cap by hand: it is still the cap, not a missing budget, and it is left alone
  host.stores.budgets.find((b) => b.limitType === 'Currency' && !b.agentId).limit = 25;
  const second = await again.ensureMany(['budget:tenant-tokens', 'budget:spend-cap', 'budget:docs-assistant-tokens', 'budget:ops-assistant-cost']);
  assert.deepEqual(second.map((r) => r.status), ['unchanged', 'unchanged', 'unchanged', 'unchanged']);
  assert.equal(host.stores.budgets.length, 4);
  assert.equal(host.writes, writes);
});
