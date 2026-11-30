// Smoke: login, status, health, modules, persistence backend, model catalogs and pre-filled defaults.
export const suite = 'smoke';

export const scenarios = [
  {
    id: 'smoke.login',
    title: 'Login, account, status and health probes',
    async run(t, ctx) {
      const { client } = ctx;
      t.must('login returned an account', ctx.me?.userId, ctx.me);
      t.check('account belongs to the requested tenant', String(ctx.me.tenantId).toLowerCase() === client.tenant.toLowerCase(), `${ctx.me.tenantId} vs ${client.tenant}`);
      t.check('account is an administrator or has lari.system.configure', ctx.isAdmin || ctx.permissions.has('lari.system.configure'), (ctx.me.roles ?? []).join(','));
      t.check('account may manage tenants and prices (lari.tenants.manage)', ctx.permissions.has('lari.tenants.manage') || ctx.isAdmin, 'pricing overrides and the tenant isolation test need it; those scenarios will be skipped');
      const status = await client.get('/api/lari/status', { expect: 200 });
      t.check('status reports a version', Boolean(status.json?.version), status.text);
      const components = status.json?.componentStatus ?? {};
      t.check('every component reports OK', Object.values(components).every((value) => value === 'OK'), components);
      t.metric('version', status.json?.version);
      for (const path of ['/health', '/health/ready', '/health/live']) {
        const response = await client.get(path, { auth: false });
        t.check(`${path} answers 200`, response.status === 200, `HTTP ${response.status} ${response.text.slice(0, 120)}`);
      }
      const authStatus = await client.get('/api/auth/status', { auth: false, expect: 200 });
      t.check('auth status is readable without a token', authStatus.json?.requiresBootstrap === false, authStatus.json);
    }
  },
  {
    id: 'smoke.modules',
    title: 'Modules: providers enabled, core modules on, Redis locks and cache',
    async run(t, ctx) {
      const byName = new Map(ctx.modules.map((module) => [module.name, module]));
      const providers = ctx.providers;
      t.must('at least one model provider module exists', providers.length > 0);
      for (const provider of providers) {
        t.metric(`provider.${provider.name}`, { enabled: provider.enabled, configured: provider.configured, missing: provider.missing });
      }
      t.check('at least one chat provider is enabled and configured', ctx.configuredProviders().length > 0, 'enable a provider and save its API key in Administration, Platform setup, System, Status');
      t.check('a non-offline chat provider is configured (real tests need one)', ctx.configuredProviders().some((provider) => provider.name !== 'local-echo') || ctx.offline, 'only the offline provider is configured');
      for (const name of ['documents', 'prompts', 'skills', 'storage-local', 'usage-analytics']) {
        const module = byName.get(name);
        if (!module) t.skipCheck(`module ${name}`, 'not registered by this host');
        else t.check(`module ${name} is enabled`, module.isEnabled, 'enable it in Platform setup, System, Status');
      }
      const redis = ctx.modules.find((module) => /redis/i.test(module.name));
      if (redis) {
        t.check("Redis shows as 'locks and cache' and is enabled", /locks and cache/i.test(redis.displayName) && redis.isEnabled, `${redis.displayName}, enabled=${redis.isEnabled}`);
      } else if (ctx.offline) t.skipCheck('Redis locks and cache module', 'the dry-run host has no Redis');
      else t.check('Redis locks and cache module is registered', false, 'no module with Redis in its name; the install should start Redis next to MongoDB');
    }
  },
  {
    id: 'smoke.persistence',
    title: 'Persistence backend of the host',
    async run(t, ctx) {
      const response = await ctx.client.get('/api/admin/modules/persistence', { expect: 200 });
      const info = response.json;
      t.metric('persistence', { backend: info.backend, durable: info.isDurable });
      if (ctx.offline && info.backend === 'memory') {
        t.skipCheck('backend is mongodb', 'dry run: the host runs in memory (expected without MongoDB)');
        t.note('Backend memory is accepted only in the offline dry run.');
      } else {
        t.check('persistence backend is mongodb', info.backend === 'mongodb', `backend=${info.backend}`);
        t.check('the backend is durable', info.isDurable === true, `isDurable=${info.isDurable}`);
      }
      t.check('the response lists the coverage (durable and in-memory areas)', Boolean(info.coverage), info);
    }
  },
  {
    id: 'smoke.model-options',
    title: 'Model catalogs, default models and agent provider options per provider',
    async run(t, ctx) {
      const configured = ctx.configuredProviders().filter((provider) => provider.name !== 'local-echo');
      if (configured.length === 0) t.requiresRealProvider('no real provider is configured (local-echo has no model catalog)');
      const catalog = (await ctx.client.get('/api/admin/agent-providers', { expect: 200 })).json ?? [];
      for (const provider of configured) {
        const options = (await ctx.client.get(`/api/admin/modules/${provider.name}/model-options`, { expect: 200 })).json;
        t.check(`${provider.name}: the live catalog was read (source catalog)`, options.source === 'catalog', `source=${options.source}${options.error ? ', error=' + options.error : ''}: the key may be wrong or the provider unreachable`);
        t.check(`${provider.name}: lists models`, (options.models ?? []).length > 0, 'empty model list');
        const entry = catalog.find((item) => item.name === provider.displayName);
        t.check(`${provider.name}: agent-providers reports no catalog error`, entry && !entry.error, entry?.error);
        t.check(`${provider.name}: default model is pre-filled`, Boolean(entry?.defaultModelId), 'no defaultModelId');
        if (entry?.defaultModelId && options.source === 'catalog') {
          t.check(`${provider.name}: the default model '${entry.defaultModelId}' is in the live catalog`, options.models.some((model) => model.id === entry.defaultModelId), 'the default is not offered by the provider');
        }
        t.metric(`models.${provider.name}`, { source: options.source, count: options.models?.length, default: entry?.defaultModelId });
        const agentOptions = await ctx.client.get(`/api/admin/agent-providers/${provider.name}/options`);
        if (agentOptions.ok) t.metric(`agentOptions.${provider.name}`, (agentOptions.json?.options ?? []).map((option) => option.name));
      }
    }
  },
  {
    id: 'smoke.stores',
    title: 'Vector and graph stores',
    async run(t, ctx) {
      const vector = (await ctx.client.get('/api/admin/modules/active-vector-store', { expect: 200 })).json;
      const active = vector?.active?.name ?? vector?.active ?? null;
      t.metric('activeVectorStore', active);
      if (ctx.offline && (!active || active === 'in-memory-vector')) t.skipCheck('active vector store is qdrant', 'dry run without Qdrant');
      else {
        // No explicit choice (active=null): the host falls back to the first enabled vector store, so read which ones are enabled.
        const modules = (await ctx.client.get('/api/admin/modules', { expect: 200 })).json ?? [];
        const enabledStores = modules.filter((module) => module.category === 'VectorStorage' && module.isEnabled).map((module) => module.name);
        t.metric('enabledVectorStores', enabledStores);
        const effective = active ?? enabledStores[0] ?? null;
        t.check('the vector store in use is qdrant', String(effective).toLowerCase().includes('qdrant'), `active=${JSON.stringify(vector?.active)}, enabled=${JSON.stringify(enabledStores)}`);
      }
      const graph = await ctx.client.get('/api/admin/graph/summary');
      t.metric('graphSummaryStatus', graph.status);
      if (graph.status === 200) t.check('graph summary is readable', true);
      else if (ctx.offline) t.skipCheck('graph summary is readable', `HTTP ${graph.status} (no graph store in the dry run)`);
      else t.check('graph summary is readable (Neo4j module)', false, `HTTP ${graph.status} ${graph.text.slice(0, 160)}`);
    }
  }
];
