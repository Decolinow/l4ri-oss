// A small PromQL reader for the dashboard checks: which metric families an expression names and which labels it selects or groups by.
// It is a tokenizer, not a parser: it knows the shapes the dashboards use (prefix aggregations `sum by (l) (...)`, selectors,
// ranges, label_replace, binary matching with on/ignoring) and reports anything else as an unknown name rather than guessing.
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
export const matchers = JSON.parse(readFileSync(new URL('./matchers.json', import.meta.url), 'utf8'));

/** Expands the `@env`-style placeholders of a spec expression to the matchers of lib/matchers.json. */
export function expandPlaceholders(expr) {
  let out = expr;
  for (const [token, matcher] of Object.entries(matchers)) out = out.split(token).join(matcher);
  return out;
}

export function loadInventory(path = new URL('../metrics.json', import.meta.url)) {
  const doc = JSON.parse(readFileSync(path, 'utf8'));
  const byName = new Map(doc.metrics.map((entry) => [entry.name, entry]));
  return { doc, byName };
}

const KEYWORDS = new Set(['by', 'without', 'on', 'ignoring', 'group_left', 'group_right', 'bool', 'and', 'or', 'unless', 'offset', 'inf', 'nan', 'atan2']);
const SERIES_SUFFIX = /_(bucket|sum|count)$/;

/** Resolves a series name to its inventory entry; a `_bucket`, `_sum` or `_count` series resolves to its histogram family. */
export function resolveSeries(name, byName) {
  if (byName.has(name)) return byName.get(name);
  const match = SERIES_SUFFIX.exec(name);
  if (match) {
    const base = byName.get(name.slice(0, -match[0].length));
    if (base && base.kind === 'histogram') return base;
  }
  return null;
}

/** Replaces every double-quoted string by "" (keeping the literals aside) so that braces and words inside them cannot confuse the scan. */
function stripStrings(text) {
  const literals = [];
  const stripped = text.replace(/"((?:[^"\\]|\\.)*)"/g, (_, body) => {
    literals.push(body);
    return '""';
  });
  return { stripped, literals };
}

function balancedEnd(text, openIndex) {
  let depth = 0;
  for (let i = openIndex; i < text.length; i++) {
    if (text[i] === '(') depth++;
    else if (text[i] === ')') {
      depth--;
      if (depth === 0) return i;
    }
  }
  return text.length - 1;
}

/** Names of the functions whose parentheses enclose `index` (innermost last). */
function enclosingFunctions(text, index) {
  const stack = [];
  for (let i = 0; i < index; i++) {
    if (text[i] === '(') {
      const before = /([A-Za-z_][A-Za-z0-9_]*)\s*$/.exec(text.slice(0, i));
      stack.push(before ? before[1] : '');
    } else if (text[i] === ')') stack.pop();
  }
  return stack;
}

/**
 * Reads one expression (placeholders already expanded).
 * Returns { metrics: Set<entry name>, unknown: string[], selectors: [{ entry, labels }], groupings: [{ labels, entries, topk, kind }], strings }.
 */
export function analyze(expression, byName) {
  const { stripped, literals } = stripStrings(expression);
  const selectors = [];
  const metrics = new Set();
  const unknown = [];

  // Selectors with a name: metric{matchers}. Matcher bodies carry label names only after string stripping.
  let rest = stripped.replace(/([A-Za-z_:][A-Za-z0-9_:]*)\s*\{([^}]*)\}/g, (_, name, body) => {
    const labels = [...body.matchAll(/([A-Za-z_][A-Za-z0-9_]*)\s*(?:=~|!~|!=|=)/g)].map((m) => m[1]);
    selectors.push({ name, labels });
    return ` ${name} `;
  });
  // Ranges and subquery brackets.
  rest = rest.replace(/\[[^\]]*\]/g, ' ');
  // Aggregation and matching clauses.
  const groupings = [];
  const clauseRe = /\b(by|without|on|ignoring|group_left|group_right)\s*\(([^)]*)\)/g;
  let work = rest;
  for (const clause of [...work.matchAll(clauseRe)]) {
    const labels = clause[2].split(',').map((label) => label.trim()).filter(Boolean);
    const kind = clause[1];
    if (kind === 'by' || kind === 'without') {
      const afterClause = clause.index + clause[0].length;
      const next = /^\s*\(/.exec(work.slice(afterClause));
      let inner = null;
      if (next) {
        const open = afterClause + next[0].length - 1;
        inner = work.slice(open, balancedEnd(work, open) + 1);
      }
      const functions = enclosingFunctions(work, clause.index);
      groupings.push({ kind, labels, inner, topk: functions.some((fn) => fn === 'topk' || fn === 'bottomk') });
    } else {
      groupings.push({ kind, labels, inner: null, topk: false });
    }
  }
  work = work.replace(clauseRe, ' ');
  // Numbers, then identifiers.
  work = work.replace(/\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b/g, ' ');
  for (const match of work.matchAll(/[A-Za-z_:][A-Za-z0-9_:]*/g)) {
    const name = match[0];
    if (KEYWORDS.has(name)) continue;
    if (/^\s*\(/.test(work.slice(match.index + name.length))) continue; // function or aggregation
    const entry = resolveSeries(name, byName);
    if (entry) metrics.add(entry.name);
    else unknown.push(name);
  }
  const selectorEntries = selectors.map((selector) => ({ ...selector, entry: resolveSeries(selector.name, byName) }));
  for (const selector of selectorEntries) if (!selector.entry && !unknown.includes(selector.name)) unknown.push(selector.name);
  const groupingEntries = groupings.map((grouping) => {
    const source = grouping.inner ?? work;
    const names = new Set();
    for (const selector of selectorEntries) if (selector.entry && (grouping.inner === null || source.includes(selector.name))) names.add(selector.entry.name);
    for (const match of source.matchAll(/[A-Za-z_:][A-Za-z0-9_:]*/g)) {
      const entry = resolveSeries(match[0], byName);
      if (entry) names.add(entry.name);
    }
    return { ...grouping, entries: [...names].map((name) => byName.get(name)) };
  });
  return { metrics, unknown, selectors: selectorEntries, groupings: groupingEntries, literals };
}

/** Every label that an inventory entry can carry, existing or planned, plus the scrape labels of its job. */
export function labelsOf(entry, doc) {
  return new Set([
    ...Object.keys(entry.labels ?? {}),
    ...Object.keys(entry.plannedLabels ?? {}),
    ...(doc.scrapeLabels?.[entry.job] ?? []),
  ]);
}

export function boundOf(entry, label) {
  return entry.labels?.[label] ?? entry.plannedLabels?.[label]?.bound ?? null;
}

/** The `needs` list a panel must declare for a set of expressions: every metric family plus every planned label it uses. */
export function requiredNeeds(expressions, byName) {
  const needs = new Set();
  for (const expression of expressions) {
    const result = analyze(expandPlaceholders(expression), byName);
    for (const name of result.metrics) needs.add(name);
    for (const selector of result.selectors) {
      if (!selector.entry) continue;
      for (const label of selector.labels) if (selector.entry.plannedLabels?.[label]) needs.add(`${selector.entry.name}.${label}`);
    }
    for (const grouping of result.groupings) {
      for (const entry of grouping.entries) {
        for (const label of grouping.labels) if (entry.plannedLabels?.[label]) needs.add(`${entry.name}.${label}`);
      }
    }
  }
  return needs;
}

export const libDirectory = here;
