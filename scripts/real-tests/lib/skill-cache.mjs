// Pure helpers of the skills.mid-conversation-* scenarios (no host, no network): the stable system prompt that makes a request long
// enough to be cached, the per-model-call table read from the UsageRecorded events of a run, the classification of the calls around a
// skill activation, and the reading of one Prometheus counter. Unit tests: scripts/tests/real-tests-skill-cache.test.mjs.
import { camelKeys, pick } from './runs.mjs';

const WORDS = [
  'ledger', 'harbor', 'orchard', 'signal', 'lantern', 'meadow', 'compass', 'granite', 'willow', 'canvas', 'beacon', 'quarry', 'saddle', 'pillar', 'thicket',
  'barrel', 'summit', 'garden', 'anchor', 'bridge', 'cobble', 'drift', 'ember', 'falcon', 'glacier', 'hollow', 'island', 'juniper', 'kettle', 'lagoon',
  'marble', 'nectar', 'oyster', 'pasture', 'quiver', 'ripple', 'timber', 'valley', 'walnut', 'yonder', 'zephyr', 'basket', 'candle', 'dune', 'fabric'
];
const FILLER = ['and', 'the', 'near', 'with', 'over', 'under', 'beside', 'across', 'toward', 'behind'];

/**
 * A deterministic block of plain English-like text of about `chars` characters. The same `chars` and `seed` always give the same text
 * (a cache needs a byte-identical prefix), and different seeds give different text (so a rerun does not read the cache of an earlier one).
 */
export function stablePrompt(chars, seed = 'seed') {
  let state = 0;
  for (const letter of String(seed)) state = (state * 31 + letter.charCodeAt(0)) >>> 0;
  const next = () => {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
    return state;
  };
  const sentences = [];
  let length = 0;
  let index = 1;
  while (length < chars) {
    const parts = [];
    for (let word = 0; word < 9; word++) parts.push(word % 3 === 1 ? FILLER[next() % FILLER.length] : WORDS[next() % WORDS.length]);
    const sentence = `Note ${index}: the ${parts.join(' ')}.`;
    sentences.push(sentence);
    length += sentence.length + 1;
    index++;
  }
  return sentences.join('\n').slice(0, chars);
}

/**
 * One row per model call of a run: the UsageRecorded events in trace order (the runtime emits one per model call, before the tool
 * events of that round). `activationSequence` is the sequence of the SkillActivated event, if the run had one: the calls whose usage
 * comes before it are `before` (the call that asked for read_skill is one of them: it still carried the old tool list), the first call
 * after it is `activation` (the first request with the appended tools) and the rest are `after`. Without an activation every row is `run`.
 */
export function callTable(events, { activationSequence = null, runId = null } = {}) {
  const rows = [];
  const ordered = [...events].filter((event) => event.type === 'UsageRecorded' && (!runId || !event.sourceRunId || event.sourceRunId === runId)).sort((a, b) => (a.sequence ?? 0) - (b.sequence ?? 0));
  for (const event of ordered) {
    const tokens = camelKeys(pick(event.data, 'tokens'));
    if (!tokens || tokens.inputTokens === undefined) continue;
    rows.push({
      call: rows.length + 1,
      sequence: event.sequence ?? null,
      phase: 'run',
      input: tokens.inputTokens ?? 0,
      output: tokens.outputTokens ?? 0,
      cacheRead: tokens.cacheReadTokens ?? 0,
      cacheWrite: tokens.cacheWriteTokens ?? 0,
      reasoning: tokens.reasoningTokens ?? 0
    });
  }
  if (activationSequence !== null && activationSequence !== undefined) {
    let activationSeen = false;
    for (const row of rows) {
      if (row.sequence !== null && row.sequence < activationSequence) row.phase = 'before';
      else if (!activationSeen) {
        row.phase = 'activation';
        activationSeen = true;
      } else row.phase = 'after';
    }
  }
  return rows;
}

/** The fraction of the prompt a call read from the cache, when the provider reports `input` as the uncached remainder (Anthropic). */
export const readShare = (row) => {
  const total = row.input + row.cacheRead + row.cacheWrite;
  return total > 0 ? row.cacheRead / total : 0;
};

/** True when any call reports a cache read or a cache write: the provider (and the request size) took part in caching at all. */
export const reportsCache = (rows) => rows.some((row) => row.cacheRead > 0 || row.cacheWrite > 0);

/**
 * What the cache did around the activation, from the rows of a run with a skill activation.
 *  - `activation`: `miss` (no cache read on the first call with the new tools), `partial` (less than half of what the call before read) or `hit`;
 *    `none` when there is no such call or no earlier call to compare with.
 *  - `recovered`: the call after the activation call reads the cache again.
 *  - `beforeStable`: every call before the activation, from the second one on, reads the cache.
 */
export function activationVerdict(rows) {
  const before = rows.filter((row) => row.phase === 'before');
  const activation = rows.find((row) => row.phase === 'activation');
  const after = rows.filter((row) => row.phase === 'after');
  const lastBefore = before.at(-1);
  let kind = 'none';
  if (activation && lastBefore) {
    if (activation.cacheRead === 0) kind = 'miss';
    else if (activation.cacheRead < lastBefore.cacheRead * 0.5) kind = 'partial';
    else kind = 'hit';
  }
  return {
    activation: kind,
    recovered: after.length > 0 && after[0].cacheRead > 0,
    beforeStable: before.length > 1 && before.slice(1).every((row) => row.cacheRead > 0),
    before: before.length,
    after: after.length
  };
}

/** A run without an activation (the control): from the second call on every call reads the cache, and the read never shrinks. */
export function controlVerdict(rows) {
  const tail = rows.slice(1);
  return {
    calls: rows.length,
    everyCallReads: tail.length > 0 && tail.every((row) => row.cacheRead > 0),
    nonDecreasing: tail.every((row, index) => row.cacheRead >= (index === 0 ? rows[0].cacheRead : tail[index - 1].cacheRead)),
    grows: tail.length > 1 && tail.at(-1).cacheRead > tail[0].cacheRead
  };
}

/**
 * What the cache did on a LATER turn of a conversation whose skill is restored at the start of the run: the tool list of the first
 * request equals the one the previous turn ended with, so the prefix is stable from the first call. `rows` are the call rows of the later
 * turn, `previousRows` those of the turn before it.
 *  - `firstCallReads`: the first call of the turn reads the cache.
 *  - `readsAtLeastPrevious`: and reads at least what the previous turn's last call read (the prefix did not shrink or change).
 *  - `everyCallReads`: every call of the turn reads the cache.
 */
export function laterTurnVerdict(rows, previousRows) {
  const first = rows[0];
  const previous = previousRows.at(-1);
  return {
    calls: rows.length,
    firstCallReads: Boolean(first) && first.cacheRead > 0,
    readsAtLeastPrevious: Boolean(first) && Boolean(previous) && first.cacheRead >= previous.cacheRead,
    everyCallReads: rows.length > 0 && rows.every((row) => row.cacheRead > 0)
  };
}

/**
 * The SkillRestored events of a run (published once at the start of a run that restored or dropped skills of the conversation), with the
 * payload in camelCase: `{ sequence, restored: [{ skillKey, version, grantedToolNames, unavailableToolNames }], dropped: [{ skillKey, reason }] }`.
 */
export function restoredSkills(events) {
  return events
    .filter((event) => event.type === 'SkillRestored')
    .map((event) => {
      const data = camelKeys(event.data) ?? {};
      return {
        sequence: event.sequence ?? null,
        restored: (data.restored ?? []).map((entry) => camelKeys(entry)),
        dropped: (data.dropped ?? []).map((entry) => camelKeys(entry))
      };
    });
}

/** Markdown lines of the table (header, separator, one line per call). */
export function formatTable(rows, title = '') {
  const lines = [];
  if (title) lines.push(title);
  lines.push('| call | phase | input | output | cache read | cache write | read share |', '| ---: | --- | ---: | ---: | ---: | ---: | ---: |');
  for (const row of rows) lines.push(`| ${row.call} | ${row.phase} | ${row.input} | ${row.output} | ${row.cacheRead} | ${row.cacheWrite} | ${(readShare(row) * 100).toFixed(0)}% |`);
  return lines;
}

/** One compact line per call, for a report note (a note is clipped at 500 characters). */
export const rowLine = (row) => `#${row.call} ${row.phase}: in ${row.input}, out ${row.output}, read ${row.cacheRead}, write ${row.cacheWrite}`;

/** The value of one counter (all label sets added up) in a Prometheus text exposition, or null when the metric is absent. */
export function readCounter(text, name) {
  let found = false;
  let sum = 0;
  for (const line of String(text ?? '').split(/\r?\n/)) {
    if (!line || line.startsWith('#')) continue;
    const match = /^([a-zA-Z_:][a-zA-Z0-9_:]*)(\{[^}]*\})?\s+([-+0-9.eE]+|NaN|\+Inf|-Inf)/.exec(line);
    if (!match || match[1] !== name) continue;
    const value = Number(match[3]);
    if (Number.isFinite(value)) {
      sum += value;
      found = true;
    }
  }
  return found ? sum : null;
}

/** The first UUID in a tool result (the result may be a plain string or wrapped in JSON). */
export function firstGuid(value) {
  const text = typeof value === 'string' ? value : JSON.stringify(value ?? '');
  return /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i.exec(text)?.[0] ?? null;
}
