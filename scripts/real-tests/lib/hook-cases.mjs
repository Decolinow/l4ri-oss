// Pure helpers of the hooks scenarios (no network): the shape of a hook of POST/PUT /api/admin/agents, the catalogue of hook
// conditions the host must accept or refuse (the closed grammar of docs/runtime/hooks-and-placeholders.md#hook-conditions), and the
// reading of the memory audit used as the witness that a hook fired. Unit-tested in scripts/tests/real-tests-hooks-skills.test.mjs.

/** The limits of the condition grammar and of the hooks of an agent (documented in docs/api/index.md#hooks-on-an-agent). */
export const HOOK_LIMITS = { conditionLength: 512, comparisons: 8, nesting: 4, hooksPerAgent: 10, nameLength: 100 };

/** One hook as the admin API takes it. `args` are the plain argument values of an ExecuteTool hook. */
export function hookDef({ name, eventType, target, args, condition, actionType = 'ExecuteTool', isEnabled = true }) {
  const hook = { name, eventType, actionType, target, isEnabled };
  if (condition !== undefined) hook.condition = condition;
  if (args !== undefined) hook.arguments = args;
  return hook;
}

/**
 * A hook whose only effect is a memory search with a unique query. The search writes an entry to the memory audit
 * (GET /api/admin/memory-policy/audit), the one effect of a hook a client can read: a hook call is not a run event.
 */
export const probeHook = ({ name, eventType, marker, condition }) => hookDef({ name, eventType, target: 'search_memory', args: { query: marker }, condition });

/** A marker that appears in no other query: unique per run and per case. */
export const probeMarker = (stamp, label) => `lari-demo-tmp-hookprobe-${stamp}-${label}`;

/** The search entries of a memory audit list that carry the marker (the detail is the normalized, truncated query). */
export function auditHits(entries, marker) {
  const needle = String(marker).toLowerCase();
  return (Array.isArray(entries) ? entries : [])
    .filter((entry) => /search/i.test(String(entry.action)) || entry.action === 1)
    .filter((entry) => String(entry.detail ?? '').toLowerCase().includes(needle));
}

// ---- conditions -----------------------------------------------------------------------------------------------------

const comparison = (index) => `message contains 'x${index}'`;

/** `count` comparisons joined with `or`. */
export const comparisons = (count) => Array.from({ length: count }, (_, index) => comparison(index)).join(' or ');

/** A comparison inside `depth` pairs of parentheses. */
export const nested = (depth) => `${'('.repeat(depth)}agent == 'x'${')'.repeat(depth)}`;

/** Conditions the grammar accepts (the first three are the examples of the documentation). */
export function validConditions() {
  return [
    { label: 'the documented tool and message filter', condition: "tool == 'search_documents' and message contains 'error'" },
    { label: 'not and parentheses', condition: "not (agent == 'billing')" },
    { label: 'type with an or', condition: "type == 'toolcallcompleted' or message startswith 'Tool'" },
    { label: 'upper-case field and operator, double quotes, endswith', condition: 'AGENT == "x" AND Message ENDSWITH "z"' },
    { label: 'a doubled quote is one quote character', condition: "message contains 'it''s'" },
    { label: 'the limit of 8 comparisons', condition: comparisons(HOOK_LIMITS.comparisons) },
    { label: 'the limit of 4 nested parentheses', condition: nested(HOOK_LIMITS.nesting) },
    { label: 'surrounding white space is trimmed', condition: "   type != 'RunFailed'   " }
  ];
}

/** Conditions the host must refuse when the agent is saved (nothing is stored). */
export function invalidConditions() {
  return [
    { label: 'an unknown field', condition: "foo == 'x'" },
    { label: 'a part of the event data that is not readable (data)', condition: "data == 'x'" },
    { label: 'an unknown operator', condition: "agent ~= 'x'" },
    { label: 'a regular expression operator (there are none)', condition: "message matches 'a.*'" },
    { label: 'an unterminated literal', condition: "agent == 'x" },
    { label: 'a missing right-hand side', condition: 'agent ==' },
    { label: 'a right-hand side that is not a literal', condition: 'agent == other' },
    { label: 'empty parentheses', condition: '()' },
    { label: 'unbalanced parentheses', condition: "(agent == 'x'" },
    { label: 'scripting', condition: "agent == 'x'; drop" },
    { label: 'more than 8 comparisons', condition: comparisons(HOOK_LIMITS.comparisons + 1) },
    { label: 'parentheses nested deeper than 4', condition: nested(HOOK_LIMITS.nesting + 1) },
    { label: 'longer than 512 characters', condition: `agent == '${'a'.repeat(HOOK_LIMITS.conditionLength)}'` }
  ];
}

// ---- definitions the API must refuse -----------------------------------------------------------------------------------

/** `count` distinct hooks that are valid in shape. */
export const manyHooks = (count, target = 'get_current_datetime') => Array.from({ length: count }, (_, index) => hookDef({ name: `h${index}`, eventType: 'RunStarted', target }));

/** The event types the runtime publishes once per streamed chunk: refused in an authored hook. */
export const PER_DELTA_EVENTS = ['OutputDeltaProduced', 'ReasoningDeltaProduced'];

/** The events that report a hook's own run: refused as the trigger of an authored hook (a hook would run on its own reports). */
export const HOOK_REPORT_EVENTS = ['HookStarted', 'HookCompleted', 'HookFailed'];

/**
 * The hook events of a run, grouped by hook name: `{ started: [events], ended: [events] }` in sequence order, plus `paired` (every start
 * has exactly one end after it) and the data of the last end event. Reads the events as the harness polls them (camelCase `data`).
 */
export function hookRuns(events) {
  const runs = new Map();
  for (const event of [...events].sort((a, b) => (a.sequence ?? 0) - (b.sequence ?? 0))) {
    if (!HOOK_REPORT_EVENTS.includes(event.type)) continue;
    const name = event.data?.hookName ?? '(no name)';
    const run = runs.get(name) ?? { name, started: [], ended: [] };
    (event.type === 'HookStarted' ? run.started : run.ended).push(event);
    runs.set(name, run);
  }
  return Object.fromEntries([...runs.values()].map((run) => {
    const end = run.ended.at(-1);
    const paired = run.started.length === run.ended.length && run.started.every((start, index) => (run.ended[index]?.sequence ?? -1) > (start.sequence ?? Infinity));
    return [run.name, { ...run, paired, type: end?.type, outcome: end?.data?.outcome, error: end?.data?.error, data: end?.data }];
  }));
}

/** The offline provider asks for a tool with `tool:<name>`; a real model gets a plain request. */
export const triggerPrompt = (local, tool = 'get_current_datetime') => (local ? `Hook probe. tool:${tool}` : `Call the tool ${tool} exactly once, then reply with the single word done.`);
