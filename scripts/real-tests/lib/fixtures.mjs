// The idempotent seed engine of the base data (fixtures/manifest.mjs). For every declared object it computes the content hash of the
// desired definition, finds the live object by its stable name, and creates it when missing, updates it in place when the stored
// hash differs, and leaves it alone when equal. Documents of the collection are uploaded only when missing, failed or changed.
// Where the hash is stored: see fixture-core.mjs. `ensure(key)` is lazy and memoized per run and orders the dependencies.
import { EndScenario, FAILED } from './report.mjs';
import { CREATED, IDENT_PREFIX, IDENT_TMP_PREFIX, PREFIX, PROVISIONAL_TEXT, TMP_PREFIX, UNCHANGED, UPDATED, countStatuses, descriptionWithHash, hashFromDescription, hashFromTags, hashOf, hashTag, hybridDrift, normalizeApiTool, planAction, planDocuments, tagsWithHash } from './fixture-core.mjs';
import { BUDGET_FIXTURES, buildManifest, COLLECTION_HYBRID, isCapBudget, isFixtureBudget, provisionalDimensions } from '../fixtures/manifest.mjs';
import { ApiClient } from './client.mjs';
import { listDocuments, pickEmbeddingProvider, probeEmbedding, uploadDocument, waitIndexed } from './rag.mjs';
import { clip, errorMessage } from './util.mjs';

const rows = (response) => (Array.isArray(response.json) ? response.json : response.json?.items ?? []);

// ---- the kinds of objects the engine and the cleanup know ---------------------------------------------------------------

/** Dependents first: deleting an agent before the tool, collection, skill or policy it uses. */
export const OBJECT_KINDS = [
  { kind: 'agent', label: 'agent', list: '/api/admin/agents', nameOf: (item) => item.name, removePath: (item) => `/api/admin/agents/${item.id}`, skip: (item) => item.isHostDefined === true || item.name === 'DefaultAgent' },
  { kind: 'collection', label: 'RAG collection', list: '/api/admin/rag/collections', nameOf: (item) => item.name, removePath: (item) => `/api/admin/rag/collections/${item.id}` },
  { kind: 'api-tool', label: 'API tool', list: '/api/admin/integrations/api-tools', nameOf: (item) => item.name ?? item.exposedName, removePath: (item) => `/api/admin/integrations/api-tools/${item.id}` },
  { kind: 'mcp-server', label: 'MCP server', list: '/api/admin/integrations/mcp-servers', nameOf: (item) => item.name, removePath: (item) => `/api/admin/integrations/mcp-servers/${item.id}` },
  { kind: 'skill', label: 'skill', list: '/api/admin/skills', nameOf: (item) => item.key, removePath: (item) => `/api/admin/skills/${encodeURIComponent(item.key)}` },
  { kind: 'prompt', label: 'prompt', list: '/api/admin/prompts', nameOf: (item) => item.key, removePath: (item) => `/api/admin/prompts/${encodeURIComponent(item.key)}` },
  { kind: 'memory-policy', label: 'memory policy', list: '/api/admin/memory/policies', nameOf: (item) => item.name, removePath: (item) => `/api/admin/memory/policies/${item.id}` },
  // A RAG policy is referenced by agents (ragPolicyId), so it goes after them like the memory policy.
  { kind: 'rag-policy', label: 'RAG policy', list: '/api/admin/rag/policies', nameOf: (item) => item.name, removePath: (item) => `/api/admin/rag/policies/${item.id}` },
  // Tenant placeholders of the platform scenarios (`lari_demo_tmp_...`); shared placeholders have another name and are never touched.
  { kind: 'placeholder', label: 'placeholder', list: '/api/admin/placeholders', nameOf: (item) => item.name, removePath: (item) => `/api/admin/placeholders/${encodeURIComponent(item.name)}`, skip: (item) => item.isShared === true }
];

/** True for a name of the base data or a transient object of the demo: `lari-demo-...` or `lari_demo_...`. */
export const isDemoName = (name) => String(name ?? '').startsWith(PREFIX) || String(name ?? '').startsWith(IDENT_PREFIX);
export const isTmpName = (name) => String(name ?? '').startsWith(TMP_PREFIX) || String(name ?? '').startsWith(IDENT_TMP_PREFIX);

/**
 * Deletes the demo objects whose name passes `filter` (default: everything of the demo), dependents first. Budgets of a deleted
 * agent go first. Returns [{ kind, name, ok, status }].
 */
export async function deleteDemoObjects(client, { filter = isDemoName, dryRun = false, includeCap = false } = {}) {
  const done = [];
  const agentBudgets = (await client.get('/api/admin/budgets')).json;
  // The demo budgets are base data: deleted with it (by shape), never by a cleanup of transient objects only.
  if (filter(`${PREFIX}budget`) && Array.isArray(agentBudgets)) {
    // The safety cap is deleted only when the caller says so (--reset-fixtures): a cleanup never removes it.
    for (const budget of agentBudgets.filter((entry) => isFixtureBudget(entry) && (includeCap || !isCapBudget(entry)))) {
      if (dryRun) {
        done.push({ kind: 'budget', name: `${budget.limitType} ${budget.period} ${budget.limit}`, ok: true, status: 0, dryRun: true });
        continue;
      }
      const removed = await client.del(`/api/admin/budgets/${budget.id}`);
      done.push({ kind: 'budget', name: `${budget.limitType} ${budget.period} ${budget.limit}`, ok: removed.ok || removed.status === 404, status: removed.status });
    }
  }
  for (const target of OBJECT_KINDS) {
    const response = await client.get(target.list);
    if (!response.ok) continue;
    for (const item of rows(response).filter((entry) => filter(target.nameOf(entry)) && !target.skip?.(entry))) {
      if (dryRun) {
        done.push({ kind: target.kind, name: target.nameOf(item), ok: true, status: 0, dryRun: true });
        continue;
      }
      if (target.kind === 'agent' && Array.isArray(agentBudgets)) {
        for (const budget of agentBudgets.filter((entry) => entry.agentId === item.id)) await client.del(`/api/admin/budgets/${budget.id}`);
      }
      const removed = await client.del(target.removePath(item));
      done.push({ kind: target.kind, name: target.nameOf(item), ok: removed.ok || removed.status === 404, status: removed.status });
    }
  }
  return done;
}

// ---- adapters: how each kind of object is found, created, updated ---------------------------------------------------------

/** The write wrapper: every change the engine makes goes through it, so a run can prove it made none. */
async function write(fx, method, path, body, options = {}) {
  fx.writes++;
  return fx.ctx.client.request(method, path, { ...options, body });
}

const asLive = (raw, extra = {}) => ({ id: raw.id ?? raw.key, name: raw.name ?? raw.key, raw, ...extra });

const ADAPTERS = {
  agent: {
    async find(fx, name) {
      return rows(await fx.ctx.client.get('/api/admin/agents', { expect: 200 })).find((item) => item.name === name) ?? null;
    },
    storedHash: (raw) => hashFromTags(raw.tags),
    live: (raw) => asLive(raw, { versionId: raw.versionId }),
    payload(spec, hash, deps) {
      const memoryPolicy = spec.memoryPolicy ? deps['memory-policy:docs']?.live : null;
      const body = {
        name: spec.name, description: spec.description, systemPrompt: spec.systemPrompt,
        chatClientName: spec.chatClientName, modelId: spec.modelId, isEnabled: spec.isEnabled,
        toolNames: spec.toolNames ?? [], knowledgeBases: spec.knowledgeBases ?? [], tags: tagsWithHash(spec.tags, hash),
        delegationTargetNames: spec.delegationTargetNames ?? []
      };
      if (memoryPolicy) body.memoryPolicyId = memoryPolicy.id;
      if (spec.skillBindings) body.skillBindings = spec.skillBindings;
      if (spec.reasoningEffort) body.reasoningEffort = spec.reasoningEffort;
      if (spec.reasoningOutput) body.reasoningOutput = spec.reasoningOutput;
      if (spec.responseSchema) body.responseSchema = spec.responseSchema;
      return body;
    },
    create: (fx, body) => write(fx, 'POST', '/api/admin/agents', body),
    update: (fx, live, body) => write(fx, 'PUT', `/api/admin/agents/${live.id}`, body)
  },
  'api-tool': {
    async find(fx, name) {
      return rows(await fx.ctx.client.get('/api/admin/integrations/api-tools', { expect: 200 })).find((item) => item.name === name) ?? null;
    },
    // No marker: the description is read by the model. The live tool is compared field by field with the declared one.
    hashSpec: (spec) => hashOf(normalizeApiTool(spec)),
    storedHash: (raw) => hashOf(normalizeApiTool(raw)),
    live: (raw) => asLive(raw, { exposedName: raw.exposedName }),
    payload: (spec) => ({ ...spec }),
    create: (fx, body) => write(fx, 'POST', '/api/admin/integrations/api-tools', body),
    update: (fx, live, body) => write(fx, 'PUT', `/api/admin/integrations/api-tools/${live.id}`, body)
  },
  skill: {
    async find(fx, name) {
      return rows(await fx.ctx.client.get('/api/admin/skills', { expect: 200 })).find((item) => item.key === name && !item.isShared) ?? null;
    },
    storedHash: (raw) => hashFromTags(raw.tags),
    live: (raw) => asLive(raw, { version: raw.version }),
    payload: (spec, hash) => ({ ...spec, tags: tagsWithHash(spec.tags, hash) }),
    create: (fx, body) => write(fx, 'POST', '/api/admin/skills', body),
    update: (fx, live, body) => write(fx, 'PUT', `/api/admin/skills/${encodeURIComponent(live.raw.key)}`, body)
  },
  prompt: {
    async find(fx, name) {
      return rows(await fx.ctx.client.get('/api/admin/prompts', { expect: 200 })).find((item) => item.key === name && !item.isShared) ?? null;
    },
    storedHash: (raw) => hashFromTags(raw.tags),
    live: (raw) => asLive(raw),
    payload: (spec, hash) => ({ ...spec, tags: tagsWithHash(spec.tags, hash) }),
    create: (fx, body) => write(fx, 'POST', '/api/admin/prompts', body),
    update: (fx, live, body) => write(fx, 'PUT', `/api/admin/prompts/${encodeURIComponent(live.raw.key)}`, body)
  },
  'memory-policy': {
    async find(fx, name) {
      return rows(await fx.ctx.client.get('/api/admin/memory/policies', { expect: 200 })).find((item) => item.name === name) ?? null;
    },
    storedHash: (raw) => hashFromDescription(raw.description),
    live: (raw) => asLive(raw),
    payload: (spec, hash) => ({ ...spec, description: descriptionWithHash(spec.description, hash) }),
    create: (fx, body) => write(fx, 'POST', '/api/admin/memory/policies', body),
    update: (fx, live, body) => write(fx, 'PUT', `/api/admin/memory/policies/${live.id}`, body)
  },
  collection: {
    async find(fx, name) {
      return rows(await fx.ctx.client.get('/api/admin/rag/collections', { expect: 200 })).find((item) => item.name === name) ?? null;
    },
    storedHash: (raw) => hashFromDescription(raw.description),
    live: (raw) => asLive(raw, { vectorStoreName: raw.vectorStoreName, embeddingDimensions: raw.embeddingDimensions, embeddingModuleName: raw.embeddingModuleName }),
    // The embedding size is measured only when the collection is created or its embedding module changes (never on an unchanged run).
    async payload(spec, hash, deps, fx, live) {
      let dimensions;
      const liveProvisional = String(live?.raw?.description ?? '').includes(PROVISIONAL_TEXT);
      const sameEmbedding = live && live.raw.embeddingModuleName === spec.module && (live.raw.embeddingModel ?? null) === (spec.model ?? null);
      if (spec.provisional) dimensions = live?.raw?.embeddingDimensions ?? provisionalDimensions(spec.module);
      // A collection whose embedding is the declared one keeps its size: the repair of a changed setting needs no probe.
      else if (sameEmbedding && !liveProvisional) dimensions = live.raw.embeddingDimensions;
      else {
        const probe = await probeEmbedding(fx.ctx, spec.module, { model: spec.model });
        if (probe.error) throw new FixtureError(`the embedding size of '${spec.module}' could not be measured: ${probe.error}`);
        dimensions = probe.dimensions;
        fx.embedding = { module: spec.module, model: spec.model, dimensions, probes: 1 };
      }
      return { name: spec.name, description: descriptionWithHash(spec.description, hash), embeddingDimensions: dimensions, isEnabled: true, embeddingModuleName: spec.module, embeddingModel: spec.model, hybridSearch: spec.hybridSearch };
    },
    create: (fx, body) => write(fx, 'POST', '/api/admin/rag/collections', body),
    async update(fx, live, body) {
      const response = await write(fx, 'PUT', `/api/admin/rag/collections/${live.id}`, body);
      if (response.status === 409 || (response.status === 400 && /dimension|embedding/i.test(response.text))) {
        // The embedding changed and the stored vectors do not fit: the collection is made again (its documents are uploaded again).
        await write(fx, 'DELETE', `/api/admin/rag/collections/${live.id}`);
        const made = await write(fx, 'POST', '/api/admin/rag/collections', body);
        made.recreated = true;
        return made;
      }
      return response;
    }
  }
};

export class FixtureError extends Error {}

// ---- the engine -----------------------------------------------------------------------------------------------------------

export class Fixtures {
  /**
   * @param ctx    the run context (client, providers, args)
   * @param options mode: 'ensure' (default: create and update) or 'no-seed' (only look: a missing object is reported as missing)
   */
  constructor(ctx, { mode = 'ensure', manifest = null } = {}) {
    this.ctx = ctx;
    this.mode = mode;
    this.manifest = manifest ?? buildManifest(ctx);
    this.entries = new Map(this.manifest.map((entry) => [entry.key, entry]));
    this.results = new Map();
    this.pending = new Map();
    this.writes = 0;
    this.embedding = null;
    this.helpers = { pickEmbeddingProvider };
  }

  keys() {
    return this.manifest.map((entry) => entry.key);
  }

  /** The keys a list of needs stands for: a trailing `*` matches a prefix (`agent:docs-assistant-*`). */
  expand(needs) {
    const keys = [];
    for (const need of needs) {
      if (need.endsWith('*')) keys.push(...this.keys().filter((key) => key.startsWith(need.slice(0, -1))));
      else keys.push(need);
    }
    return [...new Set(keys)];
  }

  /** Ensures one fixture (or every key of a `*` pattern); returns its result, or the list of results. Memoized per run. */
  async ensure(key) {
    if (key.endsWith('*')) {
      const results = [];
      for (const each of this.expand([key])) results.push(await this.ensure(each));
      return results;
    }
    if (!this.pending.has(key)) this.pending.set(key, this.#ensureOne(key));
    return this.pending.get(key);
  }

  async ensureMany(needs) {
    const results = [];
    for (const key of this.expand(needs)) results.push(await this.ensure(key));
    return results;
  }

  /** The live object of an ensured fixture (null when it was skipped or is missing). */
  live(key) {
    return this.results.get(key)?.live ?? null;
  }

  async #ensureOne(key) {
    const entry = this.entries.get(key);
    if (!entry) return this.#finish({ key, kind: 'unknown', name: key, status: 'error', reason: `no fixture '${key}' is declared in fixtures/manifest.mjs` });
    const base = { key, kind: entry.kind, name: entry.name };
    try {
      const deps = {};
      for (const need of entry.needs) {
        const dep = await this.ensure(need);
        if (!['created', 'updated', 'unchanged'].includes(dep.status)) {
          const status = dep.status === 'missing' ? 'missing' : dep.status === 'error' ? 'error' : 'skipped';
          return this.#finish({ ...base, status, cause: dep.cause ?? 'host', reason: `needs ${need}${dep.status === 'error' ? ' (failed)' : ''}: ${dep.reason}` });
        }
        deps[need] = dep;
      }
      for (const optional of entry.optional) {
        const dep = await this.ensure(optional);
        if (['created', 'updated', 'unchanged'].includes(dep.status)) deps[optional] = dep;
      }
      const planned = entry.plan(this.ctx, deps, this.helpers);
      if (planned.skip) return this.#finish({ ...base, status: 'skipped', cause: planned.cause ?? 'provider', reason: planned.skip });
      const hash = ADAPTERS[entry.kind]?.hashSpec?.(planned.spec) ?? hashOf(planned.spec);
      const result = entry.kind === 'documents' ? await this.#syncDocuments(entry, planned, hash, deps)
        : entry.kind === 'mcp-server' ? await this.#syncMcp(entry, planned, hash)
          : entry.kind === 'budget' ? await this.#syncBudget(entry, planned)
          : await this.#syncSimple(entry, planned, hash, deps);
      return this.#finish({ ...base, hash, ...result });
    } catch (error) {
      return this.#finish({ ...base, status: 'error', reason: errorMessage(error) });
    }
  }

  #finish(result) {
    this.results.set(result.key, result);
    return result;
  }

  async #syncSimple(entry, planned, hash, deps) {
    const adapter = ADAPTERS[entry.kind];
    const found = await adapter.find(this, entry.name);
    let action = planAction(Boolean(found), found ? adapter.storedHash(found) : null, hash);
    if (entry.kind === 'collection' && found) {
      const liveProvisional = String(found.description ?? '').includes(PROVISIONAL_TEXT);
      const other = found.embeddingModuleName !== planned.spec.module || (found.embeddingModel ?? null) !== (planned.spec.model ?? null);
      // A registered collection (its size measured, usually with documents) is never rebuilt because a run flag (--exclude-provider,
      // --embedding-module) picks another embedding module: that would embed everything again, twice. It is reported; --reset-fixtures rebuilds it.
      if (!liveProvisional && other) {
        return { status: UNCHANGED, stale: true, live: adapter.live(found), cause: 'host', reason: `the collection embeds with '${found.embeddingModuleName}' while this run would pick '${planned.spec.module}' (--exclude-provider or --embedding-module); it is left as it is: run --reset-fixtures --seed to register it again` };
      }
      // A scenario killed before it put the hybrid settings back leaves them changed while the stored hash still matches.
      if (action === 'unchanged' && hybridDrift(found.hybridConfig, planned.spec.hybridSearch)) action = 'update';
    }
    if (action === 'unchanged') return { status: UNCHANGED, live: adapter.live(found), cause: 'host' };
    if (this.mode === 'no-seed') {
      return found
        ? { status: UNCHANGED, stale: true, live: adapter.live(found), reason: 'the stored definition differs from the manifest (run --seed to update it)' }
        : { status: 'missing', reason: `${entry.kind} '${entry.name}' is not registered on this host (run: node scripts/real-tests/run.mjs --seed)` };
    }
    const body = await adapter.payload(planned.spec, hash, deps, this, found ? adapter.live(found) : null);
    const response = action === 'create' ? await adapter.create(this, body) : await adapter.update(this, adapter.live(found), body);
    if (![200, 201].includes(response.status)) {
      throw new FixtureError(`${action} of ${entry.kind} '${entry.name}' answered HTTP ${response.status}: ${clip(response.json?.message ?? response.text, 300)}`);
    }
    const raw = response.json;
    return { status: action === 'create' || response.recreated ? CREATED : UPDATED, live: adapter.live(raw), cause: 'host' };
  }

  /** A budget has no name: it is found by its exact definition. Created when missing, never changed (a changed value is a new budget). */
  async #syncBudget(entry, planned) {
    const { client } = this.ctx;
    const spec = planned.spec;
    let userId = null;
    if (spec.user) {
      this.userIds ??= new Map();
      if (!this.userIds.has(spec.user)) {
        try {
          const second = new ApiClient({ url: client.url, tenant: client.tenant, user: spec.user, password: process.env.LARI_TEST_PASSWORD2 });
          this.userIds.set(spec.user, (await second.get('/api/auth/me', { expect: 200 })).json.userId);
        } catch (error) {
          return { status: 'skipped', cause: 'host', reason: `the second user '${spec.user}' cannot sign in: ${clip(errorMessage(error), 160)}` };
        }
      }
      userId = this.userIds.get(spec.user);
    }
    const list = (await client.get('/api/admin/budgets', { expect: 200 })).json ?? [];
    const match = list.find((item) => (item.agentId ?? null) === spec.agent && (item.userId ?? null) === userId && item.limitType === spec.limitType && item.period === spec.period && (spec.cap || Number(item.limit) === spec.limit) && Math.abs(Number(item.alertThreshold) - spec.alertThreshold) < 1e-9);
    if (match) return { status: UNCHANGED, live: asLive(match, { name: entry.name }), cause: 'host' };
    if (this.mode === 'no-seed') return { status: 'missing', reason: `the demo budget '${entry.name}' is not registered (run: node scripts/real-tests/run.mjs --seed)`, cause: 'host' };
    // The owner raises the cap by hand: a cap with another limit is still the cap and is left as it is.
    const body = { userId, agentId: spec.agent, limitType: spec.limitType, limit: spec.limit, period: spec.period, alertThreshold: spec.alertThreshold, isActive: true, currency: spec.currency };
    if (spec.limitType === 'Tokens') body.maxTokensTotal = spec.limit;
    const created = await write(this, 'POST', '/api/admin/budgets', body);
    if (created.status !== 201) throw new FixtureError(`create of the demo budget '${entry.name}' answered HTTP ${created.status}: ${clip(created.json?.message ?? created.text, 300)}`);
    return { status: CREATED, live: asLive(created.json, { name: entry.name }), cause: 'host' };
  }

  /** The MCP server has no tag or description to hold a hash: it is compared field by field with its desired review state. */
  async #syncMcp(entry, planned, hash) {
    const { client } = this.ctx;
    const spec = planned.spec;
    const list = rows(await client.get('/api/admin/integrations/mcp-servers', { expect: 200 }));
    let server = list.find((item) => item.name === spec.name) ?? null;
    const sameServer = (item) => item.url === spec.url && String(item.transport ?? '').toLowerCase() === spec.transport && item.isEnabled === spec.isEnabled;
    const toolOf = (item) => (item?.tools ?? []).find((tool) => (tool.sourceName ?? '') === spec.review.tool || String(tool.exposedName ?? '').includes(spec.review.tool));
    const reviewed = (tool) => Boolean(tool) && tool.isEnabled === spec.review.isEnabled && /^(readonly|0)$/i.test(String(tool.risk)) && tool.requiresApproval === spec.review.requiresApproval && (tool.annotation ?? '') === spec.review.annotation;
    if (server && sameServer(server) && reviewed(toolOf(server))) {
      return { status: UNCHANGED, live: asLive(server, { toolExposedName: toolOf(server).exposedName }), cause: 'host' };
    }
    if (this.mode === 'no-seed') return { status: 'missing', reason: `the MCP server '${spec.name}' is not registered or its tool is not reviewed (run: node scripts/real-tests/run.mjs --seed)`, cause: 'host' };
    const body = { name: spec.name, transport: spec.transport, url: spec.url, command: '', isEnabled: spec.isEnabled };
    let status = UPDATED;
    if (!server) {
      const created = await write(this, 'POST', '/api/admin/integrations/mcp-servers', body);
      if (created.status === 400 && /AllowedHosts|not enabled on this host/i.test(created.text)) {
        return { status: 'skipped', cause: 'host', reason: `the host does not allow ${new URL(spec.url).host} for remote MCP servers: add it to Lari:Runtime:Mcp:AllowedHosts (Compose: LARI_MCP_ALLOWED_HOSTS in the state file, then update)` };
      }
      if (created.status !== 201) throw new FixtureError(`create of the MCP server answered HTTP ${created.status}: ${clip(created.text, 300)}`);
      server = created.json;
      status = CREATED;
    } else if (!sameServer(server)) {
      const updated = await write(this, 'PUT', `/api/admin/integrations/mcp-servers/${server.id}`, body);
      if (updated.status !== 200) throw new FixtureError(`update of the MCP server answered HTTP ${updated.status}: ${clip(updated.text, 300)}`);
      server = updated.json;
    }
    // Discovery is a connection test and a tool listing; it is repeated only when the server is new or changed, or the tool is not known.
    let tool = toolOf(server);
    if (!tool) {
      const discovered = await write(this, 'POST', `/api/admin/integrations/mcp-servers/${server.id}/discover`, {});
      if (discovered.status !== 200) {
        return { status: 'skipped', cause: 'host', reason: `the MCP server '${spec.name}' was registered but its connection test failed (HTTP ${discovered.status}): ${clip(discovered.json?.message ?? discovered.text, 200)}` };
      }
      server = discovered.json;
      tool = toolOf(server);
    }
    if (!tool) throw new FixtureError(`the MCP server '${spec.name}' does not offer the tool '${spec.review.tool}' (it offers: ${(server.tools ?? []).map((entry) => entry.sourceName).join(', ')}); set LARI_MCP_TOOL`);
    if (!reviewed(tool)) {
      const review = await write(this, 'PUT', `/api/admin/integrations/mcp-servers/${server.id}/tools/${encodeURIComponent(tool.exposedName)}`, {
        isEnabled: spec.review.isEnabled, risk: spec.review.risk, requiresApproval: spec.review.requiresApproval, requiredRoles: [], requiredPermissions: [], annotation: spec.review.annotation
      });
      if (review.status !== 200) throw new FixtureError(`the review of the MCP tool answered HTTP ${review.status}: ${clip(review.text, 300)}`);
      server = review.json;
      tool = toolOf(server);
    }
    return { status, live: asLive(server, { toolExposedName: tool.exposedName }), cause: 'host' };
  }

  /** Documents: uploaded only when missing, failed or changed (the stored hash is a tag of the document). */
  async #syncDocuments(entry, planned, hash, deps) {
    const collection = deps[entry.collectionKey ?? 'collection:docs'].live;
    const ctx = this.ctx;
    const configured = Boolean(pickEmbeddingProvider(ctx));
    if (!configured) {
      return { status: 'skipped', cause: 'provider', reason: 'no embedding provider is configured (OpenRouter or Google Gemini with a key): the documents cannot be embedded yet; the collection is registered and the documents follow on the next run' };
    }
    const desired = planned.documents.map((doc) => ({ title: doc.title, hash: doc.hash }));
    const contents = new Map(planned.documents.map((doc) => [doc.title, doc]));
    const live = (await listDocuments(ctx, collection.id)).map((doc) => ({ id: doc.id, title: doc.title, status: doc.status, hash: hashFromTags(doc.tags), corpus: (doc.tags ?? []).includes('corpus') }));
    const plan = planDocuments(desired, live);
    const counts = { total: desired.length, uploaded: plan.upload.length, replaced: plan.replace.length, unchanged: plan.unchanged.length, retried: 0, extra: 0, duplicatesRemoved: 0 };
    // Documents the manifest does not declare are left alone (never deleted: another corpus size or a document the owner added); they are reported.
    const work = plan.upload.length + plan.replace.length;
    counts.extra = plan.extra.length;
    if (this.mode === 'no-seed') {
      return work === 0
        ? { status: UNCHANGED, live: { id: collection.id, name: collection.name, documents: live.length, ready: live.filter((doc) => doc.status === 'Ready').length, counts }, cause: 'host' }
        : { status: 'missing', reason: `${plan.upload.length + plan.replace.length} corpus documents are missing, failed or changed (run: node scripts/real-tests/run.mjs --seed)`, cause: 'host' };
    }
    const started = Date.now();
    const rejected = [];
    const queue = [...plan.upload.map((item) => ({ item, replace: false })), ...plan.replace.map((item) => ({ item, replace: true }))];
    const worker = async () => {
      for (let next = queue.shift(); next; next = queue.shift()) {
        const doc = contents.get(next.item.title);
        this.writes++;
        const upload = await uploadDocument(ctx, collection.id, { fileName: doc.fileName, title: doc.title, content: doc.content, tags: `${doc.tag ?? 'corpus'},${hashTag(doc.hash)}`, importance: doc.importance ?? 3, replace: next.replace });
        if (!(upload.doc && [200, 201, 202].includes(upload.status))) {
          rejected.push({ title: doc.title, status: upload.status, error: upload.error });
          continue;
        }
        // The server keys documents by content, not by title: a changed file is a NEW document, so the older copies of the title go now.
        for (const id of next.item.staleIds ?? []) if (id !== upload.doc.id) await removeStale(id);
      }
    };
    const removeStale = async (id) => {
      this.writes++;
      const removed = await ctx.client.del(`/api/admin/rag/documents/${id}`);
      if (removed.status === 204 || removed.status === 404) counts.duplicatesRemoved++;
      else rejected.push({ title: id, status: removed.status, error: `the older copy could not be deleted: ${clip(removed.text, 200)}` });
    };
    for (const item of plan.stale) await removeStale(item.id);
    await Promise.all([worker(), worker(), worker()]);
    let state = work > 0 || counts.duplicatesRemoved > 0 ? await waitIndexed(ctx, collection.id, { expected: desired.length }) : null;
    // A document that failed indexing (a provider hiccup, a rate limit) gets one retry through the real retry route.
    if (state && state.failed.length > 0) {
      for (const doc of state.failed) {
        this.writes++;
        await ctx.client.post(`/api/admin/rag/documents/${doc.id}/retry`, {});
        counts.retried++;
      }
      state = await waitIndexed(ctx, collection.id, { expected: desired.length });
    }
    const docs = state ? state.docs : await listDocuments(ctx, collection.id);
    const failed = docs.filter((doc) => doc.status === 'Failed').map((doc) => `${doc.title}: ${doc.error ?? 'failed'}`);
    const ready = docs.filter((doc) => doc.status === 'Ready');
    const info = { id: collection.id, name: collection.name, documents: docs.length, ready: ready.length, chunks: ready.reduce((sum, doc) => sum + (doc.chunkCount ?? 0), 0), counts, rejected, failed, indexingSeconds: Math.round((Date.now() - started) / 1000), docs };
    if (rejected.length > 0 || failed.length > 0) {
      return { status: 'error', reason: `${rejected.length} uploads were refused and ${failed.length} documents failed indexing: ${clip([...rejected.map((item) => `${item.title}: ${item.error}`), ...failed].join(' | '), 400)}`, live: info };
    }
    return { status: work === 0 && counts.duplicatesRemoved === 0 ? UNCHANGED : work === 0 ? UPDATED : counts.unchanged === 0 && counts.replaced === 0 ? CREATED : UPDATED, live: info, cause: 'host' };
  }

  /** Puts a fixture back to its manifest definition now (a scenario that changed it calls this in a deferred cleanup). */
  async restore(key) {
    const entry = this.entries.get(key);
    const result = this.results.get(key);
    const adapter = ADAPTERS[entry?.kind];
    if (!entry || !result?.live || !adapter?.update) return;
    const planned = entry.plan(this.ctx, Object.fromEntries(entry.needs.map((need) => [need, this.results.get(need)])), this.helpers);
    if (!planned.spec) return;
    const hash = hashOf(planned.spec);
    const body = await adapter.payload(planned.spec, hash, {}, this, result.live);
    const found = await adapter.find(this, entry.name);
    if (found) await adapter.update(this, adapter.live(found), body);
  }

  /** The results of the ensured fixtures in manifest order, for the report. */
  summary() {
    const order = this.keys();
    return [...this.results.values()].sort((a, b) => order.indexOf(a.key) - order.indexOf(b.key)).map((result) => ({
      key: result.key, kind: result.kind, name: result.name, status: result.status, hash: result.hash ?? null,
      id: result.live?.id ?? null, versionId: result.live?.versionId ?? null, version: result.live?.version ?? null,
      reason: result.reason ?? null, stale: result.stale ?? false,
      ...(result.kind === 'documents' && result.live ? { documents: result.live.documents, ready: result.live.ready, chunks: result.live.chunks, counts: result.live.counts } : {}),
      ...(result.kind === 'collection' && result.live ? { embeddingDimensions: result.live.embeddingDimensions, embeddingModule: result.live.embeddingModuleName } : {})
    }));
  }

  counts() {
    return countStatuses([...this.results.values()]);
  }

  /** Deletes the objects of the base data (and the transient ones) and forgets what was ensured. */
  async reset() {
    const done = await deleteDemoObjects(this.ctx.client, { filter: isDemoName, includeCap: true });
    this.writes += done.length;
    this.results.clear();
    this.pending.clear();
    return done;
  }
}

// ---- for the scenarios ----------------------------------------------------------------------------------------------------

/**
 * The live object of a fixture a scenario needs. A fixture that cannot exist on this host ends the scenario: requires-real-provider
 * when no provider is configured, skipped when the host does not allow it; a missing one (with --no-seed) or an error fails it.
 */
export async function useFixture(t, ctx, key) {
  const result = await ctx.fixtures.ensure(key);
  if (result.status === 'skipped') {
    if (result.cause === 'provider') t.requiresRealProvider(result.reason);
    t.skip(result.reason);
  }
  if (result.status === 'missing') throw new EndScenario(FAILED, `the fixture ${key} is missing: ${result.reason}`);
  if (result.status === 'error') throw new EndScenario(FAILED, `the fixture ${key} could not be registered: ${result.reason}`);
  if (result.live?.id) t.addEvidence(result.kind === 'agent' ? 'agentId' : `${result.kind}Id`, result.live.id);
  return result.live;
}

/** The transient name of a scenario object: `lari-demo-tmp-<scenario>`; identifier-style for tools and servers. */
export const tmpName = (suffix) => `${TMP_PREFIX}${suffix}`;
export const tmpIdent = (suffix) => `${IDENT_TMP_PREFIX}${suffix.replace(/-/g, '_')}`;
export { COLLECTION_HYBRID };

/** The safety cap: { limit, spend, remaining, currency } from the budget progress, or null when there is none. */
export async function readSpendCap(client) {
  const response = await client.get('/api/admin/budgets/progress');
  const rows = response.ok ? (response.json?.tenantBudgets ?? response.json?.budgets ?? []) : [];
  const row = rows.find((entry) => !entry.agentId && !entry.userId && entry.limitType === 'Currency' && entry.period === 'Lifetime');
  if (!row) return null;
  return { limit: Number(row.limit), spend: Number(row.currentSpend), remaining: Number(row.remaining ?? row.limit - row.currentSpend), currency: row.currency ?? 'USD' };
}

/** Prints the cap, the spend and what remains; warns below 0.50. Returns the cap. */
export async function printSpendCap(client) {
  const cap = await readSpendCap(client).catch(() => null);
  if (!cap) {
    console.log('Safety cap: no tenant-wide Lifetime cost budget on this host (run --seed to register the demo budgets).');
    return null;
  }
  console.log(`Safety cap: ${cap.limit.toFixed(2)} ${cap.currency} for the whole install, spent ${cap.spend.toFixed(4)}, remaining ${cap.remaining.toFixed(4)}.`);
  if (cap.remaining < 0.5) console.log(`WARNING: only ${cap.remaining.toFixed(4)} ${cap.currency} remain under the safety cap: model runs will be refused soon. Raise the cap in Administration, Budgets (the harness never edits it).`);
  return cap;
}

/** True when a failed result is the safety cap speaking (a tenant-scope budget refusal naming the cap), not a product failure. */
export function isCapRefusal(result, cap) {
  if (result.status !== 'failed') return false;
  const texts = [result.reason, ...result.checks.filter((check) => check.status === 'failed').map((check) => check.name + ' ' + (check.detail ?? ''))].join(' ');
  if (!/budget/i.test(texts) || !/exceeded/i.test(texts) || !/Scope: Tenant/.test(texts)) return false;
  // The tenant-scope and per-embedding scenarios refuse on purpose with their own tiny budget: only a message naming the cap limit counts there.
  if (['budgets.tenant-scope', 'budgets.per-embedding'].includes(result.id)) return Boolean(cap) && texts.includes(String(cap.limit));
  return true;
}

/** The console block of a seed or of the fixtures a run ensured. */
export function printFixtures(results, { writes = 0, title = 'Base data (Lari Docs Support Desk, names lari-demo-...)' } = {}) {
  console.log(title);
  for (const result of results) {
    const where = result.live?.id ? ` ${result.live.id}` : '';
    const note = ['skipped', 'missing', 'error'].includes(result.status) ? `  - ${result.reason}` : result.stale ? `  - stale: ${result.reason}` : '';
    const counts = result.kind === 'documents' ? result.live?.counts : null;
    const documents = counts ? `  (${counts.uploaded} uploaded, ${counts.replaced} replaced, ${counts.unchanged} unchanged, ${result.live.ready}/${counts.total} ready)` : '';
    console.log(`  ${result.status.padEnd(9)} ${String(result.kind).padEnd(13)} ${result.name}${where}${documents}${note}`);
  }
  const c = countStatuses(results);
  console.log(`Fixtures: ${c.created} created, ${c.updated} updated, ${c.unchanged} unchanged, ${c.skipped} skipped${c.missing ? `, ${c.missing} missing` : ''}${c.error ? `, ${c.error} failed` : ''}; ${writes} writes to the host.`);
}
