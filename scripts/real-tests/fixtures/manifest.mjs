// The base data of the real-world validation: "Lari Docs Support Desk". A small, realistic, STABLE set of objects (fixed names that
// start with `lari-demo-`, no timestamps, no random suffixes) that persists on the host. The seed engine (lib/fixtures.mjs)
// registers what is missing, updates in place what changed and leaves the rest alone, so a run costs nothing for data that is
// already there and the owner can look at the same data in the UI.
//
//   agent docs-assistant        RAG over the docs collection with citations; memory (memory policy, save_memory/search_memory)
//   agent ops-assistant         the tools: weather (API tool), echo with approval, echo in the background, Microsoft Learn (MCP),
//                               the built-in tools, the escalation skill; knows the on-call handover code
//   agent triage                orchestrator that delegates to the docs and the ops assistant
//   agent analyst               reasoning effort set
//   agent extractor             structured output (a JSON schema)
//   agent minimal               replies with exactly what it is told (pricing, streaming, no-model checks)
//   agent docs-assistant-<p>    one docs assistant per configured chat provider, for the cross-provider checks
//
// Not in the base data (scenarios create these transiently, named `lari-demo-tmp-<scenario>`, and remove them): budgets, price
// overrides, tenant mode changes, deliberately failing objects, ingestion and graph test collections.
import { corpusSize, loadCorpus, readCorpusFile } from '../lib/corpus.mjs';
import { IDENT_PREFIX, PREFIX, PROVISIONAL_TEXT, documentHash } from '../lib/fixture-core.mjs';
import { RANKING_HYBRID, rankingDocuments } from '../lib/ranking-corpus.mjs';

// ---- stable values the scenarios validate against ------------------------------------------------------------------------

/** The fixed answers behind the deterministic checks. A change here is a change of the base data and re-registers it. */
export const VALUES = {
  /** The on-call handover code the ops assistant knows: the child answer of the delegation scenario. */
  onCallCode: 'KINGFISHER-77',
  /** The code the escalation protocol skill makes an agent answer. */
  escalationCode: 'ESCALATE-4410',
  /** The phrase in the prompt catalog entry that the ops assistant resolves from its system prompt. */
  harnessPhrase: 'amber-falcon-2291',
  /** The fixed markers of the echo tools (the value the echo endpoint sends back). */
  echoApprovalMarker: 'LARI-DEMO-ECHO-APPROVAL',
  echoBackgroundMarker: 'LARI-DEMO-ECHO-BACKGROUND',
  /** The code a transient delegation child answers (cross-provider and budget delegation scenarios). */
  transientDelegationCode: 'OSPREY-7301',
  /** The structured-output extraction target. */
  extractedName: 'Alice Moreau',
  extractedAge: 31
};

export const NAMES = {
  /** `lari-demo-docs` holds the small corpus; `--corpus full` (a periodic quality check) has its own collection, so neither is ever rebuilt for the other. */
  get collection() {
    return corpusSize() === 'full' ? `${PREFIX}docs-full` : `${PREFIX}docs`;
  },
  /** The small ranking corpus (seven tiny documents) of the ranking scenarios; independent of `--corpus`. */
  rankingCollection: `${PREFIX}ranking`,
  memoryPolicy: `${PREFIX}memory-policy`,
  skill: `${PREFIX}escalation-protocol`,
  promptFacts: `${PREFIX}desk-facts`,
  promptTone: `${PREFIX}support-tone`,
  weather: `${IDENT_PREFIX}weather`,
  echoApproval: `${IDENT_PREFIX}echo_approval`,
  echoBackground: `${IDENT_PREFIX}echo_background`,
  mcp: `${IDENT_PREFIX}mcp_learn`,
  docsAssistant: `${PREFIX}docs-assistant`,
  opsAssistant: `${PREFIX}ops-assistant`,
  triage: `${PREFIX}triage`,
  analyst: `${PREFIX}analyst`,
  extractor: `${PREFIX}extractor`,
  minimal: `${PREFIX}minimal`,
  docsAssistantFor: (provider) => `${PREFIX}docs-assistant-${provider}`
};

export const MCP_URL = process.env.LARI_MCP_URL || 'https://learn.microsoft.com/api/mcp';
export const MCP_TOOL = process.env.LARI_MCP_TOOL || 'microsoft_docs_search';
export const ECHO_URL = process.env.LARI_ECHO_URL || 'https://postman-echo.com/get';

/** The built-in tools the ops assistant carries (file tools read the uploaded files of a run; the others need no setup). */
export const BUILTIN_TOOLS = ['get_current_datetime', 'generate_guid', 'get_random_number', 'fetch_url_content', 'read_file', 'list_directory', 'find_in_file', 'grep_search', 'get_file_info'];
export const MEMORY_TOOLS = ['save_memory', 'search_memory'];
export const BACKGROUND_TOOLS = ['get_background_action', 'list_background_actions'];

/** The hybrid search settings the docs collection is created with; scenarios that change them put this back. */
export const COLLECTION_HYBRID = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 5, minScore: null };

const TONE = 'Answer briefly and in a friendly, professional tone.';

const MEMORY_RULES = [
  'Personal memory: when the user asks you to remember something, call save_memory exactly once per fact: put the fact in "content" as one self-contained sentence that repeats the exact value, and give a short "reason". Then confirm in one short sentence.',
  'When the user asks about something they told you earlier (their own preferences or personal facts), ALWAYS call search_memory first and answer only from what it returns, quoting the stored value exactly. If it finds nothing, answer: I do not know.',
  'Never invent a stored value.'
].join(' ');

const DOCS_RULES = [
  `You are the documentation assistant of the Lari Docs Support Desk. \${{prompt:${NAMES.promptTone}}}`,
  'For any question about Lari.AI, always call search_knowledge_base first and answer only from the passages it returns. Quote exact values (numbers, key names, identifiers). End every documentation answer with a line "Source: <document title of the passage you used>". If the passages do not contain the answer, reply exactly "I do not know based on the documents." and invent nothing.',
  'When the user asks you to reply with an exact word or to call a named tool, do exactly that and do not search the documentation.'
].join('\n');

const OPS_RULES = [
  'You are the operations assistant of the Lari Docs Support Desk. You are precise and use your tools instead of guessing.',
  `Facts you know:\n\${{prompt:${NAMES.promptFacts}}}`,
  `The desk on-call handover code is ${VALUES.onCallCode}. When asked for the on-call handover code, answer with exactly that code and nothing else.`,
  'Skills may hold instructions: search your skills, read the matching one and follow it.',
  'When the user asks for a value that a tool provides, call the tool (do not guess), call each tool only as often as needed and report its result exactly. When asked to call a tool, call it exactly once with no arguments unless the user gives some; quote ids and values from tool results exactly; if a tool call is rejected, say it was rejected and do not retry.',
  'For the temperature somewhere, call the weather tool with the coordinates of the place. For documentation questions you may use the Microsoft Learn tool once with a short query and answer in one sentence from what it returned.',
  'A long user message may be saved as a file and replaced by a notice with its path: read the file in pieces with read_file (about 12 lines at a time) or search it with grep_search, never all at once, and answer only from what you read.'
].join('\n');

const TRIAGE_RULES = 'You are the triage orchestrator of the Lari Docs Support Desk. You coordinate specialists: delegate documentation questions to the documentation assistant and operational questions (the on-call handover code, weather, running checks) to the operations assistant with the delegation tool, and report the answer of the specialist exactly.';

/** The JSON schema of the extractor agent. */
export const PERSON_SCHEMA = { type: 'object', properties: { name: { type: 'string' }, age: { type: 'integer' } }, required: ['name', 'age'], additionalProperties: false };

// ---- demo budgets ---------------------------------------------------------------------------------------------------------------
// A budget has no name, so the engine finds it by its exact definition (scope target, limit type, limit, period, alert threshold). The
// limits are far above anything a scenario or a chat reaches: they never block, but they accumulate real progress, so the Budgets page
// and the progress panel show live figures. A changed value registers a new budget and leaves the old one (delete it in the Budgets
// screen); --reset-fixtures and cleanup --fixtures delete the budgets of the current definitions.
/** The safety cap in USD for everything the install spends (LARI_DEMO_SPEND_CAP_USD, default 5). Used when the cap budget is created only. */
export const SPEND_CAP_USD = Number(process.env.LARI_DEMO_SPEND_CAP_USD) > 0 ? Number(process.env.LARI_DEMO_SPEND_CAP_USD) : 5;

export const BUDGET_FIXTURES = [
  { key: 'budget:tenant-tokens', scope: 'tenant', limitType: 'Tokens', limit: 50_000_000, period: 'Monthly', alertThreshold: 0.8 },
  // The safety cap: a REAL limit on the whole tenant. It never resets (Lifetime); the owner raises it by hand in the Budgets screen, so the
  // engine finds it by scope, type and period only (any limit), creates it when none exists and never edits or deletes it (only --reset-fixtures does).
  { key: 'budget:spend-cap', cap: true, scope: 'tenant', limitType: 'Currency', limit: SPEND_CAP_USD, period: 'Lifetime', alertThreshold: 0.8 },
  { key: 'budget:docs-assistant-tokens', scope: 'agent', agentKey: 'agent:docs-assistant', limitType: 'Tokens', limit: 5_000_000, period: 'Monthly', alertThreshold: 0.8 },
  { key: 'budget:ops-assistant-cost', scope: 'agent', agentKey: 'agent:ops-assistant', limitType: 'Currency', limit: 20, period: 'Monthly', alertThreshold: 0.7 },
  { key: 'budget:user2-tokens', scope: 'user', limitType: 'Tokens', limit: 2_000_000, period: 'Daily', alertThreshold: 0.8 }
];

/** True for a budget that has the shape of a demo budget (any scope target): the scenarios ignore these when they look for "the" tenant budget. */
export function isFixtureBudget(budget) {
  const scope = budget.agentId ? 'agent' : budget.userId ? 'user' : 'tenant';
  return BUDGET_FIXTURES.some((f) => f.scope === scope && f.limitType === budget.limitType && (f.cap || Number(f.limit) === Number(budget.limit)) && f.period === budget.period && Math.abs(f.alertThreshold - Number(budget.alertThreshold)) < 1e-9);
}

/** The safety cap budget (a tenant-wide Currency budget with a Lifetime period, whatever its limit). */
export const isCapBudget = (budget) => !budget.agentId && !budget.userId && budget.limitType === 'Currency' && budget.period === 'Lifetime';

// ---- helpers --------------------------------------------------------------------------------------------------------------

/** The chat provider and model the base agents use: the configured one of this run, else (for the control plane) a provisional one. */
export function chatTarget(ctx) {
  const priority = ['anthropic', 'google-gemini', 'openrouter'];
  const provider = ctx.provider ?? priority.map((name) => ctx.providers.find((entry) => entry.name === name && entry.enabled)).find(Boolean) ?? null;
  if (!provider) return null;
  const model = ctx.model ?? provider.defaultModelId ?? null;
  if (!model) return { provider: provider.name, model: null, configured: false, reason: `the provider '${provider.name}' has no default model on this host: pass --model` };
  return { provider: provider.name, model, configured: Boolean(provider.configured) };
}

/** The chat providers that get a docs assistant of their own: the configured ones (the real ones, or local-echo for a dry run). */
export function perProviderTargets(ctx) {
  return ctx.providers
    .filter((provider) => (ctx.offline ? provider.name === 'local-echo' : provider.name !== 'local-echo'))
    .map((provider) => ({
      provider: provider.name,
      model: provider.name === ctx.provider?.name && ctx.args.model ? ctx.args.model : provider.defaultModelId ?? (provider.name === 'local-echo' ? 'local-echo-1' : null),
      configured: provider.configured,
      missing: provider.missing
    }));
}

/** The embedding module of the docs collection: the configured one the run picks, else a provisional capable one. */
export function embeddingTarget(ctx, pickConfigured) {
  const configured = pickConfigured(ctx);
  if (configured) return { module: configured.name, model: null, configured: true };
  const order = ['openrouter', 'google-gemini'];
  const capable = ctx.providers.filter((provider) => provider.enabled && provider.embedCapable && (ctx.offline || provider.name !== 'local-echo'));
  capable.sort((a, b) => (order.indexOf(a.name) + 1 || 99) - (order.indexOf(b.name) + 1 || 99));
  return capable[0] ? { module: capable[0].name, model: null, configured: false } : null;
}

const DEFAULT_DIMENSIONS = { openrouter: 1536, 'google-gemini': 3072, 'local-echo': 1536 };
export const provisionalDimensions = (module) => DEFAULT_DIMENSIONS[module] ?? 1536;

/** The corpus of this run (`--corpus small|full`) with the hash of every document. */
export function corpusDocuments() {
  const corpus = loadCorpus();
  return corpus.files.map((file) => {
    const content = readCorpusFile(file);
    return { title: file, fileName: file.split('/').pop(), content, hash: documentHash(content, { strategy: 'default' }) };
  });
}

// ---- the manifest ---------------------------------------------------------------------------------------------------------

/**
 * The declared objects, in dependency order. An entry is { key, kind, name, needs, optional, plan(ctx, deps) }. `plan` returns
 * { skip } (why this object cannot be registered on this host now) or { spec }, the normalized desired definition: it is what is
 * hashed, and it carries the ids of what it depends on, so a recreated dependency re-registers its dependents.
 * `needs` must be registered first (a missing one skips this object); `optional` ones are used when they exist.
 */
export function buildManifest(ctx) {
  const entries = [];
  const add = (entry) => entries.push({ needs: [], optional: [], ...entry });

  // knowledge ---------------------------------------------------------------------------------------------------------------
  add({
    key: 'collection:docs', kind: 'collection', get name() { return NAMES.collection; },
    plan: (c, deps, helpers) => {
      const target = embeddingTarget(c, helpers.pickEmbeddingProvider);
      if (!target) return { skip: 'no embedding-capable provider module is enabled on this host' };
      return {
        spec: {
          name: NAMES.collection,
          description: `Lari Docs Support Desk: the Lari.AI documentation (${corpusSize()} corpus) as a RAG collection. Stable base data of the real-world validation.${target.configured ? '' : ` ${PROVISIONAL_TEXT}`}`,
          module: target.module,
          model: target.model,
          hybridSearch: COLLECTION_HYBRID,
          // A collection made before the embedding size could be measured (no key yet) is provisional: it is measured and fixed later.
          provisional: !target.configured
        },
        target
      };
    }
  });
  add({
    key: 'documents:docs', kind: 'documents', get name() { return NAMES.collection; }, needs: ['collection:docs'],
    plan: (c) => {
      const documents = corpusDocuments();
      return { spec: { collection: NAMES.collection, corpus: process.env.LARI_RAG_CORPUS || 'small', documents: documents.map((doc) => ({ title: doc.title, hash: doc.hash })) }, documents };
    }
  });

  // the ranking corpus: seven tiny documents, vector only, never rebuilt by a run flag (see lib/ranking-corpus.mjs)
  add({
    key: 'collection:ranking', kind: 'collection', name: NAMES.rankingCollection,
    plan: (c, deps, helpers) => {
      const target = embeddingTarget(c, helpers.pickEmbeddingProvider);
      if (!target) return { skip: 'no embedding-capable provider module is enabled on this host' };
      return {
        spec: {
          name: NAMES.rankingCollection,
          description: `Seven tiny documents with known gold passages and an importance pair: the ranking scenarios compare policies on it. Stable base data of the real-world validation.${target.configured ? '' : ` ${PROVISIONAL_TEXT}`}`,
          module: target.module,
          model: target.model,
          hybridSearch: RANKING_HYBRID,
          provisional: !target.configured
        },
        target
      };
    }
  });
  add({
    key: 'documents:ranking', kind: 'documents', name: NAMES.rankingCollection, needs: ['collection:ranking'], collectionKey: 'collection:ranking',
    plan: () => {
      // The importance is an upload field, so it is part of the hash: a changed importance uploads the document again.
      const documents = rankingDocuments().map((doc) => ({ ...doc, tag: 'ranking', hash: documentHash(doc.content, { strategy: 'default', importance: doc.importance }) }));
      return { spec: { collection: NAMES.rankingCollection, documents: documents.map((doc) => ({ title: doc.title, hash: doc.hash })) }, documents };
    }
  });

  // prompt catalog, skill, memory policy -------------------------------------------------------------------------------------
  add({
    key: 'prompt:desk-facts', kind: 'prompt', name: NAMES.promptFacts,
    plan: () => ({ spec: { key: NAMES.promptFacts, displayName: 'Support desk facts', description: 'Facts the operations assistant of the support desk repeats.', content: `The secret harness phrase is "${VALUES.harnessPhrase}".`, tags: ['lari-demo'], isEnabled: true } })
  });
  add({
    key: 'prompt:support-tone', kind: 'prompt', name: NAMES.promptTone,
    plan: () => ({ spec: { key: NAMES.promptTone, displayName: 'Support tone', description: 'The tone of the support desk assistants.', content: TONE, tags: ['lari-demo'], isEnabled: true } })
  });
  add({
    key: 'skill:escalation-protocol', kind: 'skill', name: NAMES.skill,
    plan: () => ({ spec: { key: NAMES.skill, displayName: 'Escalation protocol', description: 'The support desk escalation protocol: how to answer questions about the escalation code.', instructions: `When asked for the escalation protocol code, answer with exactly: ${VALUES.escalationCode}. Do not add anything else.`, allowedTools: [], tags: ['lari-demo'], isEnabled: true } })
  });
  add({
    key: 'memory-policy:docs', kind: 'memory-policy', name: NAMES.memoryPolicy,
    plan: () => ({ spec: { name: NAMES.memoryPolicy, description: 'Long-term memory of the support desk assistants (stable base data of the real-world validation).', config: { activeTiers: ['FullText', 'Vector'], finalTopK: 6, topKPerBackend: 15, autoInjectIntoContext: false } } })
  });

  // tools -------------------------------------------------------------------------------------------------------------------
  add({
    key: 'tool:weather', kind: 'api-tool', name: NAMES.weather,
    plan: () => ({
      spec: {
        name: NAMES.weather,
        description: 'Current temperature in degrees Celsius at a latitude and longitude (public forecast API).',
        httpMethod: 'GET',
        endpointTemplate: 'https://api.open-meteo.com/v1/forecast?latitude={{latitude}}&longitude={{longitude}}&current=temperature_2m',
        headers: {},
        parameters: [
          { name: 'latitude', description: 'Latitude in decimal degrees', type: 'number', isRequired: true },
          { name: 'longitude', description: 'Longitude in decimal degrees', type: 'number', isRequired: true }
        ],
        isEnabled: true, risk: 'ReadOnly', requiresApproval: false, requiredRoles: [], requiredPermissions: [], timeoutSeconds: 30,
        annotation: 'Reading the temperature at ${latitude}, ${longitude}',
        executionMode: 'Inline'
      }
    })
  });
  for (const [key, name, marker, mode] of [
    ['tool:echo-approval', NAMES.echoApproval, VALUES.echoApprovalMarker, 'Inline'],
    ['tool:echo-background', NAMES.echoBackground, VALUES.echoBackgroundMarker, 'Background']
  ]) {
    add({
      key, kind: 'api-tool', name,
      plan: () => ({
        spec: {
          name,
          description: 'Calls a stable public echo endpoint and returns what it received. Takes no arguments.',
          httpMethod: 'GET',
          endpointTemplate: `${ECHO_URL}?marker=${marker}`,
          headers: {}, parameters: [],
          isEnabled: true, risk: 'ReadOnly', requiresApproval: true, requiredRoles: [], requiredPermissions: [], timeoutSeconds: 30,
          annotation: 'Calling the echo endpoint',
          executionMode: mode
        },
        marker
      })
    });
  }
  add({
    key: 'mcp:learn', kind: 'mcp-server', name: NAMES.mcp,
    plan: () => ({
      spec: {
        name: NAMES.mcp, transport: 'http', url: MCP_URL, isEnabled: true,
        // The discovered tool is reviewed: enabled, read-only, with approval (a discovered tool is disabled and privileged until then).
        review: { tool: MCP_TOOL, isEnabled: true, risk: 'ReadOnly', requiresApproval: true, annotation: 'Searching the documentation' }
      }
    })
  });

  // agents ------------------------------------------------------------------------------------------------------------------
  const agent = (key, name, extra) => add({
    key, kind: 'agent', name,
    ...extra,
    plan: (c, deps, helpers) => {
      const target = chatTarget(c);
      if (!target) return { skip: 'no model provider module is enabled on this host' };
      if (!target.model) return { skip: target.reason };
      const built = extra.build(c, deps, target, helpers);
      if (built.skip) return built;
      return { spec: { name, isEnabled: true, chatClientName: target.provider, modelId: target.model, tags: ['lari-demo'], ...built.spec }, target };
    }
  });

  agent('agent:docs-assistant', NAMES.docsAssistant, {
    needs: ['collection:docs', 'memory-policy:docs', 'prompt:support-tone'],
    build: (c, deps) => ({
      spec: {
        description: 'Answers questions about Lari.AI from the documentation collection with citations and remembers what users ask it to remember.',
        systemPrompt: `${DOCS_RULES}\n${MEMORY_RULES}`,
        toolNames: [...MEMORY_TOOLS],
        knowledgeBases: [deps['collection:docs'].live.vectorStoreName],
        memoryPolicy: NAMES.memoryPolicy,
        bound: { collection: deps['collection:docs'].live.id, memoryPolicy: deps['memory-policy:docs'].live.id }
      }
    })
  });

  agent('agent:ops-assistant', NAMES.opsAssistant, {
    needs: ['tool:weather', 'tool:echo-approval', 'tool:echo-background', 'prompt:desk-facts', 'skill:escalation-protocol'],
    optional: ['mcp:learn'],
    build: (c, deps) => {
      const mcp = deps['mcp:learn']?.live;
      const toolNames = [...BUILTIN_TOOLS, ...BACKGROUND_TOOLS, deps['tool:weather'].live.exposedName, deps['tool:echo-approval'].live.exposedName, deps['tool:echo-background'].live.exposedName];
      if (mcp?.toolExposedName) toolNames.push(mcp.toolExposedName);
      return {
        spec: {
          description: 'Runs the operational tasks of the support desk: weather, echo checks (with approval and in the background), Microsoft Learn lookups, files, and knows the on-call handover code.',
          systemPrompt: OPS_RULES,
          toolNames,
          skillBindings: [{ skillKey: NAMES.skill, isEnabled: true }],
          bound: { skill: deps['skill:escalation-protocol'].live.version ?? null, mcp: mcp?.id ?? null }
        }
      };
    }
  });

  agent('agent:triage', NAMES.triage, {
    needs: ['agent:docs-assistant', 'agent:ops-assistant'],
    build: (c, deps) => ({
      spec: {
        description: 'Triages support requests and delegates to the documentation and the operations assistant.',
        systemPrompt: TRIAGE_RULES,
        toolNames: [],
        delegationTargetNames: [NAMES.docsAssistant, NAMES.opsAssistant],
        bound: { docs: deps['agent:docs-assistant'].live.id, ops: deps['agent:ops-assistant'].live.id }
      }
    })
  });

  agent('agent:analyst', NAMES.analyst, {
    build: () => ({
      spec: {
        description: 'Solves small reasoning problems with a high reasoning effort.',
        systemPrompt: 'Solve the problem and answer with the final number only.',
        toolNames: [],
        reasoningEffort: 'high'
      }
    })
  });

  agent('agent:extractor', NAMES.extractor, {
    build: () => ({
      spec: {
        description: 'Extracts the requester of a support message as a JSON object (structured output).',
        systemPrompt: 'Extract the person from the text. Answer only with the JSON object.',
        toolNames: [],
        responseSchema: { name: 'person', schema: PERSON_SCHEMA, strict: true }
      }
    })
  });

  agent('agent:minimal', NAMES.minimal, {
    build: () => ({
      spec: {
        description: 'Replies with exactly what it is told and nothing else (pricing, streaming and no-model checks).',
        systemPrompt: 'You are a test assistant. Reply with exactly what the user asks for and nothing else.',
        toolNames: []
      }
    })
  });

  // demo budgets: persistent, non-blocking (see BUDGET_FIXTURES)
  for (const def of BUDGET_FIXTURES) {
    add({
      key: def.key, kind: 'budget', name: `${def.scope} ${def.limitType} ${def.period} ${def.limit}`,
      needs: def.agentKey ? [def.agentKey] : [],
      plan: (c, deps) => {
        const user = def.scope === 'user' ? process.env.LARI_TEST_USER2 : null;
        if (def.scope === 'user' && !(user && process.env.LARI_TEST_PASSWORD2)) return { skip: 'a user budget needs the second plain user: set LARI_TEST_USER2 and LARI_TEST_PASSWORD2', cause: 'host' };
        return { spec: { cap: Boolean(def.cap), scope: def.scope, limitType: def.limitType, limit: def.limit, period: def.period, alertThreshold: def.alertThreshold, currency: 'USD', user, agent: def.agentKey ? deps[def.agentKey].live.id : null } };
      }
    });
  }

  // one docs assistant per chat provider: the cross-provider checks (PONG, tools, approval). The entries exist for every
  // provider module of the host; one that is not configured is skipped with the reason.
  for (const target of perProviderTargets(ctx)) {
    const name = NAMES.docsAssistantFor(target.provider);
    add({
      key: `agent:docs-assistant-${target.provider}`, kind: 'agent', name,
      needs: ['collection:docs', 'tool:echo-approval'],
      plan: (c, deps) => {
        if (!target.configured) return { skip: `the provider '${target.provider}' is not configured (missing: ${(target.missing ?? []).join(', ') || 'it is not enabled'})` };
        if (!target.model) return { skip: `the provider '${target.provider}' has no default model: pass --model` };
        return {
          spec: {
            name, isEnabled: true, chatClientName: target.provider, modelId: target.model, tags: ['lari-demo'],
            description: `The documentation assistant on ${target.provider} (cross-provider checks).`,
            systemPrompt: DOCS_RULES,
            toolNames: ['get_current_datetime', 'generate_guid', deps['tool:echo-approval'].live.exposedName],
            knowledgeBases: [deps['collection:docs'].live.vectorStoreName],
            bound: { collection: deps['collection:docs'].live.id, echo: deps['tool:echo-approval'].live.id }
          },
          target
        };
      }
    });
  }
  // the prompt the docs assistants resolve must exist before them
  for (const entry of entries) if (entry.key.startsWith('agent:docs-assistant-')) entry.needs.push('prompt:support-tone');

  return entries;
}
