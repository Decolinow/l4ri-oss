// The shared context of a harness run: the client, the object prefix, the discovered providers and the cleanup registry.
import { PERSIST_PREFIX, TMP_PREFIX } from './fixture-core.mjs';
import { errorMessage, sleep, stamp } from './util.mjs';

const PRIORITY = ['anthropic', 'google-gemini', 'openrouter'];

export class Context {
  constructor({ client, args }) {
    this.client = client;
    this.args = args;
    this.stamp = args.stamp ?? stamp();
    this.prefix = `rt-${this.stamp}-`;
    this.keep = Boolean(args.keep);
    this.cleanups = [];
    this.findings = [];
    this.sessions = new Set();
    this.providers = [];
    this.provider = null;
    this.model = null;
    this.offline = false;
    this.me = null;
  }

  /** The stable name of an object that must survive between the two phases of the persistence suite: `lari-persist-<suffix>` (no timestamp, not swept at the start of a run). */
  persist(suffix) {
    return `${PERSIST_PREFIX}${suffix}`;
  }

  /** The stable name of a transient per-scenario object: `lari-demo-tmp-<suffix>` (no timestamp, no random part). */
  tmp(suffix) {
    return `${TMP_PREFIX}${suffix}`;
  }

  /** Remembers a chat session created by a run so it is deleted again (a session also holds the saved long messages). */
  trackSession(sessionId) {
    if (!sessionId || this.sessions.has(sessionId)) return;
    this.sessions.add(sessionId);
    this.defer(`delete session ${sessionId}`, () => this.client.del(`/api/lari/sessions/${sessionId}`));
  }

  finding(text) {
    if (!this.findings.includes(text)) this.findings.push(text);
  }

  /** Registers a cleanup action. `always` cleanups also run with --keep (host-wide changes such as a price override). */
  defer(label, fn, { always = false, scenario = false } = {}) {
    this.cleanups.push({ label, fn, always, scenario });
  }

  /** Runs the cleanups in reverse. With scenarioOnly only the ones registered for the end of a scenario run (and are dropped). */
  async cleanup({ scenarioOnly = false } = {}) {
    const failures = [];
    const pending = this.cleanups.filter((entry) => !scenarioOnly || entry.scenario);
    this.cleanups = this.cleanups.filter((entry) => !pending.includes(entry));
    for (const entry of pending.reverse()) {
      if (this.keep && !entry.always) continue;
      try {
        await entry.fn();
      } catch (error) {
        failures.push(`${entry.label}: ${errorMessage(error)}`);
      }
    }
    return failures;
  }

  /** Reads the account, the modules and the model providers; picks the chat provider and model of this run. */
  async init() {
    const { client, args } = this;
    this.me = (await client.get('/api/auth/me', { expect: 200 })).json;
    this.permissions = new Set(this.me.permissions ?? []);
    this.isAdmin = (this.me.roles ?? []).includes('Administrator');

    const modules = (await client.get('/api/admin/modules', { expect: 200 })).json ?? [];
    this.modules = modules;
    const catalog = (await client.get('/api/admin/agent-providers')).json;
    const providers = [];
    for (const module of modules.filter((entry) => entry.category === 'ModelProvider')) {
      const parameters = (await client.get(`/api/admin/modules/${module.name}/parameters`)).json;
      const list = parameters?.parameters ?? parameters ?? [];
      const entry = Array.isArray(catalog) ? catalog.find((item) => item.name === module.displayName) : null;
      providers.push({
        name: module.name,
        displayName: module.displayName,
        enabled: module.isEnabled,
        configured: module.isEnabled && (module.missingRequiredParameters ?? []).length === 0,
        missing: module.missingRequiredParameters ?? [],
        embedCapable: Array.isArray(list) && list.some((parameter) => parameter.name === 'EmbedModel'),
        defaultModelId: entry?.defaultModelId ?? list.find((parameter) => ['Model', 'ModelId'].includes(parameter.name))?.defaultValue ?? null,
        catalogError: entry?.error ?? null,
        parameters: list
      });
    }
    // Providers the operator took out of this run (no credit, for example) are treated as not configured.
    const excluded = new Set((args['exclude-provider'] ?? '').split(',').map((name) => name.trim().toLowerCase()).filter(Boolean));
    for (const provider of providers) {
      if (excluded.has(provider.name.toLowerCase())) {
        provider.configured = false;
        provider.missing = [...provider.missing, 'excluded by --exclude-provider'];
      }
    }
    this.providers = providers;

    const wanted = args.provider?.toLowerCase();
    const configured = providers.filter((provider) => provider.configured);
    let chosen = null;
    if (wanted) {
      chosen = providers.find((provider) => provider.name.toLowerCase() === wanted || provider.displayName.toLowerCase() === wanted) ?? null;
      if (!chosen) throw new Error(`The provider '${args.provider}' is not a module of this host (known: ${providers.map((provider) => provider.name).join(', ')}).`);
    } else {
      chosen = PRIORITY.map((name) => configured.find((provider) => provider.name === name)).find(Boolean)
        ?? configured.find((provider) => provider.name !== 'local-echo')
        ?? configured.find((provider) => provider.name === 'local-echo')
        ?? null;
    }
    this.provider = chosen;
    this.offline = chosen?.name === 'local-echo';
    this.model = args.model ?? chosen?.defaultModelId ?? (this.offline ? 'local-echo-1' : null);
    this.chatReady = Boolean(chosen?.configured && this.model);
    return this;
  }

  configuredProviders() {
    return this.providers.filter((provider) => provider.configured);
  }

  /** Why a model-backed scenario cannot run here, or null when it can. */
  chatUnavailableReason() {
    if (!this.provider) return 'no model provider module exists on this host';
    if (!this.provider.configured) return `the provider '${this.provider.name}' is not configured (missing: ${this.provider.missing.join(', ') || 'it is not enabled'})`;
    if (!this.model) return 'no model could be chosen: pass --model';
    return null;
  }

  /**
   * Creates a TRANSIENT agent on the chat provider of this run (stable name `lari-demo-tmp-<suffix>`), removed again at the end of the
   * run. An agent that is not the subject of the scenario comes from the fixtures instead (useFixture). A leftover of a stopped run
   * with the same name is removed first. Returns the agent response.
   */
  async createAgent(suffix, overrides = {}) {
    const { client } = this;
    const name = overrides.name ?? this.tmp(suffix);
    const budgets = (await client.get('/api/admin/budgets')).json ?? [];
    for (const leftover of ((await client.get('/api/admin/agents')).json ?? []).filter((agent) => agent.name === name)) {
      for (const budget of budgets.filter((entry) => entry.agentId === leftover.id)) await client.del(`/api/admin/budgets/${budget.id}`);
      await client.del(`/api/admin/agents/${leftover.id}`);
    }
    const body = {
      name,
      description: `Real-world validation agent (${suffix}).`,
      systemPrompt: 'You are a precise test assistant. Follow the instructions of the user exactly and answer briefly.',
      chatClientName: overrides.provider ?? this.provider.name,
      modelId: overrides.model ?? this.model,
      isEnabled: true,
      toolNames: [],
      knowledgeBases: [],
      tags: ['lari-demo-tmp'],
      ...overrides.body
    };
    const response = await client.post('/api/admin/agents', body, { expect: [200, 201] });
    const agent = response.json;
    this.defer(`delete agent ${body.name}`, () => client.del(`/api/admin/agents/${agent.id}`));
    return agent;
  }

  async setModuleEnabled(name, enabled) {
    await this.client.put(`/api/admin/modules/${name}`, { isEnabled: enabled }, { expect: 200 });
  }

  /** Sets a module parameter and registers the revert to `previous` (the previous value is read first). */
  async setModuleParameter(module, parameter, value, { restore = true } = {}) {
    const { client } = this;
    const current = (await client.get(`/api/admin/modules/${module}/parameters`, { expect: 200 })).json;
    const list = current?.parameters ?? current ?? [];
    const before = list.find((entry) => entry.name === parameter);
    await client.put(`/api/admin/modules/${module}/parameters/${parameter}`, { value }, { expect: 204 });
    if (restore) {
      const previous = before?.currentValue ?? before?.value ?? '';
      this.defer(`restore ${module}.${parameter}`, () => client.put(`/api/admin/modules/${module}/parameters/${parameter}`, { value: previous ?? '' }), { always: true });
    }
    return before;
  }

  /** Waits until a check holds (polls), for state the host updates in the background (ledgers, indexing). */
  async until(check, { timeoutMs = 20_000, intervalMs = 700 } = {}) {
    const started = Date.now();
    let last;
    while (Date.now() - started < timeoutMs) {
      last = await check();
      if (last) return last;
      await sleep(intervalMs);
    }
    return last;
  }
}
