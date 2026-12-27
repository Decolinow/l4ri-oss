#!/usr/bin/env node
// Mechanical audit of constrained values that are still plain text.
//
// It enumerates (1) every module parameter declared by a module descriptor in the backend sources and (2) every text
// input of the web frontend, flags the ones whose name or description suggests a constrained value (patterns in
// field-patterns.json) and reports how each is declared. The regression test (scripts/tests/audit-fields.test.mjs)
// fails when a flagged item is a plain string without an entry in justifications.json.
//
// Usage: node scripts/audit-fields/audit-fields.mjs [--out <directory>]
//   --out  writes descriptors.json, descriptors.md, frontend.json and frontend.md there; without it a summary is printed.

import { existsSync, mkdirSync, readFileSync, readdirSync, statSync, writeFileSync } from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
export const repoRoot = resolve(here, '..', '..');
export const patterns = JSON.parse(readFileSync(join(here, 'field-patterns.json'), 'utf8'));
// Every file under justifications/ holds { "descriptors": { "module.Parameter": "reason" }, "frontend": { "file::identity": "reason" } };
// they are merged, so each area keeps its own file.
export const justifications = { descriptors: {}, frontend: {} };
for (const file of readdirSync(join(here, 'justifications')).filter((name) => name.endsWith('.json')).sort()) {
  const part = JSON.parse(readFileSync(join(here, 'justifications', file), 'utf8'));
  Object.assign(justifications.descriptors, part.descriptors ?? {});
  Object.assign(justifications.frontend, part.frontend ?? {});
}

const nameRules = Object.entries(patterns.name).map(([key, source]) => [key, new RegExp(source, 'i')]);
const descriptionRules = Object.entries(patterns.description).map(([key, source]) => [key, new RegExp(source, 'i')]);

const DECLARED_TYPES = new Set(['Enum', 'Bool', 'Int', 'Decimal', 'Url', 'List', 'Secret']);

function walk(directory, accept, found = []) {
  for (const entry of readdirSync(directory)) {
    if (['node_modules', 'bin', 'obj', 'dist', '.git', '.claude'].includes(entry)) continue;
    const full = join(directory, entry);
    const info = statSync(full);
    if (info.isDirectory()) walk(full, accept, found);
    else if (accept(full)) found.push(full);
  }
  return found;
}

// ---------------------------------------------------------------- C# descriptor parser

/** Reads a balanced group that starts at `open` (an opening bracket); returns the index after the closing one. */
function skipGroup(text, open) {
  const pairs = { '(': ')', '[': ']', '{': '}' };
  const stack = [pairs[text[open]]];
  let i = open + 1;
  while (i < text.length && stack.length) {
    const c = text[i];
    if (c === '"') {
      i = skipString(text, i);
      continue;
    }
    if (c === "'") {
      i = skipChar(text, i);
      continue;
    }
    if (c === '/' && text[i + 1] === '/') {
      i = text.indexOf('\n', i);
      if (i < 0) return text.length;
      continue;
    }
    if (pairs[c]) stack.push(pairs[c]);
    else if (c === stack[stack.length - 1]) stack.pop();
    i++;
  }
  return i;
}

function skipChar(text, start) {
  const end = text.indexOf("'", text[start + 1] === "\\" ? start + 3 : start + 2);
  return end < 0 || end - start > 4 ? start + 1 : end + 1;
}

function skipString(text, start) {
  const verbatim = text[start - 1] === '@' || (text[start - 1] === '$' && text[start - 2] === '@') || (text[start - 1] === '@' && text[start - 2] === '$');
  let i = start + 1;
  while (i < text.length) {
    if (verbatim) {
      if (text[i] === '"' && text[i + 1] === '"') i += 2;
      else if (text[i] === '"') return i + 1;
      else i++;
    } else if (text[i] === '\\') i += 2;
    else if (text[i] === '"') return i + 1;
    else i++;
  }
  return i;
}

/** Splits an argument list at top-level commas. */
function splitArguments(text) {
  const parts = [];
  let depthStart = 0;
  let i = 0;
  while (i < text.length) {
    const c = text[i];
    if (c === '"') i = skipString(text, i);
    else if (c === "'") i = skipChar(text, i);
    else if (c === '/' && text[i + 1] === '/') {
      const end = text.indexOf('\n', i);
      text = text.slice(0, i) + (end < 0 ? '' : text.slice(end));
    } else if (c === '(' || c === '[' || c === '{') i = skipGroup(text, i);
    else if (c === ',') {
      parts.push(text.slice(depthStart, i).trim());
      depthStart = ++i;
    } else i++;
  }
  const last = text.slice(depthStart).trim();
  if (last) parts.push(last);
  return parts;
}

/** Evaluates an expression made of string literals joined with + ; anything else is returned as `{ raw }`. */
function evaluate(expression) {
  if (expression === undefined) return { value: null };
  const text = expression.trim();
  if (text === 'null') return { value: null };
  const pieces = [];
  let i = 0;
  let pure = true;
  while (i < text.length) {
    const c = text[i];
    if (/\s|\+/.test(c)) {
      i++;
      continue;
    }
    if (c === '"') {
      const end = skipString(text, i);
      const body = text.slice(i + 1, end - 1);
      const verbatim = text[i - 1] === '@';
      pieces.push(verbatim ? body.replace(/""/g, '"') : body.replace(/\\(["\\nt])/g, (_, ch) => ({ n: ' ', t: ' ' })[ch] ?? ch));
      i = end;
      continue;
    }
    pure = false;
    break;
  }
  return pure && pieces.length ? { value: pieces.join('') } : { raw: text };
}

const HELPERS = {
  // call name -> positional meaning
  'new ModuleParameterDefinition': { positional: ['name', 'display', 'description', 'required', 'secret', 'default'] },
  Parameter: { positional: ['name', 'display', 'description', 'default'], fixed: { required: false, secret: false } },
  SpeechParameter: { positional: ['name', 'display', 'description', 'default'], fixed: { required: false, secret: false } },
  ReadOnlyParameter: { positional: ['name', 'display', 'description', 'required', 'default'], fixed: { secret: false, readOnly: true } },
  ReadOnlySecretParameter: { positional: ['name', 'display', 'description'], fixed: { required: false, secret: true, readOnly: true } },
};

/** Numeric constants of the backend as `Class.Name`, to resolve a range bound written as a constant. */
function collectNumericConstants(files) {
  const constants = new Map();
  for (const file of files) {
    const text = readFileSync(file, 'utf8');
    const types = [...text.matchAll(/\b(?:class|record|struct)\s+(\w+)/g)];
    for (const m of text.matchAll(/\bconst (?:int|long|double|decimal) (\w+)\s*=\s*(-?\d[\d_]*(?:\.\d+)?)[LlMmDd]?\s*;/g)) {
      const type = types.filter((candidate) => candidate.index < m.index).pop()?.[1];
      if (type) constants.set(`${type}.${m[1]}`, Number(m[2].replaceAll('_', '')));
    }
  }
  return constants;
}

function parseInitializer(text, numericConstants) {
  const meta = {};
  const type = /\bType\s*=\s*ModuleParameterType\.(\w+)/.exec(text);
  if (type) meta.type = type[1];
  // A literal or a `Class.Name` constant; anything else counts as no bound.
  const numeric = (key) => {
    const m = new RegExp(`\\b${key}\\s*=\\s*(-?[\\d.]+|[A-Za-z_][\\w.]*)`).exec(text);
    if (!m) return undefined;
    return /^-?[\d.]/.test(m[1]) ? Number(m[1]) : numericConstants.get(m[1].split('.').slice(-2).join('.'));
  };
  meta.min = numeric('Min');
  meta.max = numeric('Max');
  const unit = /\bUnit\s*=\s*"([^"]*)"/.exec(text);
  if (unit) meta.unit = unit[1];
  const source = /\bOptionsSource\s*=\s*([\w.]+)/.exec(text);
  if (source) meta.optionsSource = source[1];
  const pattern = /\bValidationPattern\s*=\s*(@?"(?:[^"\\]|\\.|"")*")/.exec(text);
  if (pattern) meta.validationPattern = true;
  meta.allowCustomValue = /\bAllowCustomValue\s*=\s*true/.test(text);
  meta.readOnly = /\bIsReadOnly\s*=\s*true/.test(text);
  const allowed = /\bAllowedValues\s*=\s*/.exec(text);
  if (allowed) {
    let start = allowed.index + allowed[0].length;
    const open = text.slice(start).search(/[[{(]/);
    if (open >= 0 && text.slice(start, start + open).trim().length === 0) {
      const body = text.slice(start + open, skipGroup(text, start + open));
      meta.allowedValues = [...body.matchAll(/new(?:\s+ModuleParameterOption)?\(\s*"([^"]*)"/g)].map((m) => m[1]);
      if (!meta.allowedValues.length) meta.allowedValuesRaw = body.slice(0, 80);
    } else meta.allowedValuesRaw = text.slice(start, start + 60);
  }
  return meta;
}

/** String constants of the backend by name, to resolve a descriptor name given as a constant. */
function collectConstants(files) {
  const constants = new Map();
  for (const file of files) {
    const text = readFileSync(file, 'utf8');
    for (const m of text.matchAll(/(?:const|static readonly) string (\w+)\s*=\s*([^;]+);/g)) {
      const list = constants.get(m[1]) ?? [];
      list.push({ file, expression: m[2].trim() });
      constants.set(m[1], list);
    }
  }
  return constants;
}

function resolveName(expression, file, constants, depth = 0) {
  const literal = /^"([^"]*)"$/.exec(expression);
  if (literal) return literal[1];
  if (depth > 4) return null;
  const identifier = /([A-Za-z_]\w*)$/.exec(expression)?.[1];
  const candidates = identifier ? (constants.get(identifier) ?? []).filter((c) => c.expression !== expression) : [];
  const project = (f) => f.replaceAll('\\', '/').split('/Lari/')[1]?.split('/')[0];
  const chosen = candidates.find((c) => c.file === file) ?? candidates.find((c) => project(c.file) === project(file)) ?? (candidates.length === 1 ? candidates[0] : null);
  return chosen ? resolveName(chosen.expression, chosen.file, constants, depth + 1) : null;
}

export function scanDescriptors(root = repoRoot) {
  const files = walk(join(root, 'Lari'), (f) => f.endsWith('.cs') && !/Tests?[\\/]|\.Tests\.|Benchmarks/.test(f) && !/Lari\.AI\.Core[\\/]Modules[\\/]Domain/.test(f));
  const constants = collectConstants(files);
  const numericConstants = collectNumericConstants(files);
  const result = [];
  let rawCount = 0;
  const callPattern = /(new ModuleParameterDefinition|(?<![\w.])(?:Parameter|SpeechParameter|ReadOnlyParameter|ReadOnlySecretParameter))\s*\(/g;
  for (const file of files) {
    const text = readFileSync(file, 'utf8');
    if (!/ModuleParameterDefinition|ReadOnlyParameter|SpeechParameter|\bParameter\(/.test(text)) continue;
    const descriptors = [...text.matchAll(/new ModuleDescriptor\s*\(\s*(?:"([^"]+)"|([\w.]+))/g)].map((m) => ({ index: m.index, name: m[1] ?? resolveName(m[2], file, constants) ?? `dynamic:${file.split(/[\\/]/).pop().replace('.cs', '')}:${m[2]}` }));
    for (const match of text.matchAll(callPattern)) {
      const lineStart = text.lastIndexOf('\n', match.index) + 1;
      const before = text.slice(lineStart, match.index);
      // Skip the declarations of the helpers and anything that is not a call (return type, comments).
      if (/\b(static|private|public|internal)\b/.test(before) || /^\s*\/\//.test(before) || /ModuleParameterDefinition\s*$/.test(before)) continue;
      const helper = HELPERS[match[1]];
      const open = match.index + match[0].length - 1;
      const close = skipGroup(text, open);
      const args = splitArguments(text.slice(open + 1, close - 1));
      let tail = text.slice(close).match(/^\s*(?:with\s*)?\{/);
      const initializer = tail ? text.slice(close, skipGroup(text, close + tail[0].length - 1)) : '';
      const values = { ...(helper.fixed ?? {}) };
      const named = {};
      args.forEach((arg, index) => {
        const namedMatch = /^(\w+)\s*:\s*([\s\S]*)$/.exec(arg);
        if (namedMatch && !arg.startsWith('"')) {
          const key = { IsRequired: 'required', IsSecret: 'secret', DefaultValue: 'default', defaultValue: 'default', name: 'name', displayName: 'display', description: 'description' }[namedMatch[1]] ?? namedMatch[1];
          named[key] = namedMatch[2];
        } else if (helper.positional[index]) values[helper.positional[index]] = arg;
      });
      Object.assign(values, named);
      const descriptor = [...descriptors].reverse().find((d) => d.index < match.index);
      const meta = parseInitializer(initializer, numericConstants);
      const field = (key) => (typeof values[key] === 'string' ? evaluate(values[key]) : { value: values[key] ?? null });
      const nameValue = field('name');
      const description = field('description');
      const display = field('display');
      const defaultValue = field('default');
      const secret = String(values.secret) === 'true' || values.secret === true;
      const line = text.slice(0, match.index).split('\n').length;
      rawCount++;
      result.push({
        module: descriptor?.name ?? '(none)',
        file: relative(root, file).replaceAll('\\', '/'),
        line,
        name: nameValue.value ?? nameValue.raw,
        displayName: display.value ?? display.raw ?? '',
        description: description.value ?? description.raw ?? '',
        defaultValue: defaultValue.value ?? (defaultValue.raw ? `<${defaultValue.raw}>` : null),
        required: String(values.required) === 'true',
        secret,
        readOnly: meta.readOnly || values.readOnly === true,
        declaredType: meta.type ?? (secret ? 'Secret' : null),
        allowedValues: meta.allowedValues ?? null,
        optionsSource: meta.optionsSource ?? null,
        allowCustomValue: meta.allowCustomValue,
        min: meta.min ?? null,
        max: meta.max ?? null,
        unit: meta.unit ?? null,
        validationPattern: meta.validationPattern === true,
        dynamicName: nameValue.value === undefined,
        isHelper: match[1] !== 'new ModuleParameterDefinition',
        closeIndex: close,
        initializerOpen: tail ? close + tail[0].length - 1 : null,
      });
    }
  }
  return { parameters: result, parsed: rawCount };
}

/** Count of parameter definitions by a plain text scan, to prove the parser skipped none. */
export function countDefinitionSites(root = repoRoot) {
  const files = walk(join(root, 'Lari'), (f) => f.endsWith('.cs') && !/Tests?[\\/]|\.Tests\.|Benchmarks/.test(f) && !/Lari\.AI\.Core[\\/]Modules[\\/]Domain/.test(f));
  let count = 0;
  for (const file of files) {
    for (const line of readFileSync(file, 'utf8').split('\n')) {
      if (/^\s*\/\//.test(line)) continue;
      for (const hit of line.matchAll(/new ModuleParameterDefinition\s*\(|(?<![\w.])(?:Parameter|SpeechParameter|ReadOnlyParameter|ReadOnlySecretParameter)\s*\(/g)) {
        if (!/\b(static|private|public|internal)\b/.test(line.slice(0, hit.index))) count++;
      }
    }
  }
  return count;
}

export function flagDescriptor(parameter) {
  const reasons = [];
  for (const [key, rule] of nameRules) if (rule.test(String(parameter.name))) reasons.push(`name:${key}`);
  const text = `${parameter.displayName} ${parameter.description}`;
  for (const [key, rule] of descriptionRules) if (rule.test(text)) reasons.push(`description:${key}`);
  if (parameter.defaultValue !== null && /^(true|false)$/i.test(String(parameter.defaultValue))) reasons.push('default:boolean');
  if (parameter.defaultValue !== null && /^-?\d+(\.\d+)?$/.test(String(parameter.defaultValue))) reasons.push('default:number');
  return reasons;
}

export function classifyDescriptor(parameter) {
  const reasons = flagDescriptor(parameter);
  const declared = parameter.declaredType !== null && DECLARED_TYPES.has(parameter.declaredType);
  const typed = declared || (parameter.allowedValues?.length ?? 0) > 0;
  const key = `${parameter.module}.${parameter.name}`;
  const justification = justifications.descriptors?.[key];
  let status;
  if (parameter.secret) status = 'secret';
  else if (typed) status = 'declared';
  else if (reasons.length === 0) status = 'free-text';
  else if (justification) status = 'justified';
  else status = 'UNRESOLVED';
  return { ...parameter, key, reasons, status, justification: justification ?? null };
}

// ---------------------------------------------------------------- frontend scan

const INPUT_TAGS = /<(Input\.TextArea|Input\.Password|Input\.Search|Input|AutoComplete|ComposerInput|LariTextField|LariTextArea|LariFormInput|LariFormTextarea|FormInput|FormTextarea|textarea|input)(?=[\s/>])/g;

/** The English text of a translated prop (`t('Name')` is `Name`), so a field keeps its identity. */
function untranslated(text) {
  return text?.replace(/^\s*t\(\s*(['"])((?:\\.|(?!\1).)*)\1.*\)\s*$/s, '$2') ?? '';
}

function attribute(tag, name) {
  const quoted = new RegExp(`\\b${name}\\s*=\\s*"([^"]*)"`).exec(tag);
  if (quoted) return quoted[1];
  const braced = new RegExp(`\\b${name}\\s*=\\s*\\{`).exec(tag);
  if (!braced) return null;
  const open = braced.index + braced[0].length - 1;
  return tag.slice(open + 1, skipGroup(tag, open) - 1).trim();
}

export function scanFrontend(root = repoRoot) {
  const base = join(root, 'frontend');
  // The component gallery only demonstrates controls with sample values; its inputs are not application fields.
  const files = walk(base, (f) => /\.tsx$/.test(f) && !/[\\/]tests?[\\/]|\.test\.tsx$/.test(f) && !/frontend[\\/]apps[\\/]gallery[\\/]/.test(f));
  const result = [];
  for (const file of files) {
    const text = readFileSync(file, 'utf8');
    for (const match of text.matchAll(INPUT_TAGS)) {
      // The tag ends at the first '>' outside braces and strings.
      let i = match.index + 1;
      let depth = 0;
      while (i < text.length) {
        const c = text[i];
        if (c === '"' || c === "'") {
          const end = text.indexOf(c, i + 1);
          i = end < 0 ? i + 1 : end + 1;
          continue;
        }
        if (c === '{') depth++;
        else if (c === '}') depth--;
        else if (c === '>' && depth === 0) break;
        i++;
      }
      const tag = text.slice(match.index, i + 1);
      const lineStart = text.lastIndexOf('\n', match.index) + 1;
      const context = text.slice(Math.max(0, match.index - 700), match.index);
      const labelMatch = [...context.matchAll(/\blabel\s*=\s*(?:"([^"]*)"|\{([^}]*)\})/g)].pop();
      const labelTextMatch = [...context.matchAll(/<(?:label|Typography\.Text|Text)[^>]*>([^<{]+)</g)].pop();
      const label = labelMatch ? (labelMatch[1] ?? labelMatch[2]) : (labelTextMatch?.[1] ?? '');
      const ariaLabel = attribute(tag, 'aria-label') ?? attribute(tag, 'ariaLabel') ?? '';
      const placeholder = attribute(tag, 'placeholder') ?? '';
      const value = attribute(tag, 'value') ?? attribute(tag, 'defaultValue') ?? '';
      const name = attribute(tag, 'name') ?? attribute(tag, 'id') ?? attribute(tag, 'data-testid') ?? '';
      const type = attribute(tag, 'type') ?? '';
      const identity = ([ariaLabel, label, placeholder, name, value].map(untranslated).find(Boolean) || '(unnamed)').replace(/\s+/g, ' ').slice(0, 80);
      const fileRel = relative(root, file).replaceAll('\\', '/');
      result.push({
        file: fileRel,
        line: text.slice(0, match.index).split('\n').length,
        component: match[1],
        type: type || (match[1] === 'Input.Password' ? 'password' : ''),
        label: label.replace(/\s+/g, ' ').trim(),
        ariaLabel,
        placeholder,
        value: value.replace(/\s+/g, ' ').slice(0, 80),
        name,
        key: `${fileRel}::${identity}`,
        lineText: text.slice(lineStart, text.indexOf('\n', match.index)).trim().slice(0, 120),
      });
    }
  }
  return result;
}

export function classifyFrontend(field) {
  const haystack = [field.label, field.ariaLabel, field.placeholder, field.name, field.value];
  const reasons = [];
  for (const [key, rule] of nameRules) if (haystack.some((part) => part && rule.test(part))) reasons.push(`name:${key}`);
  const justification = justifications.frontend?.[field.key];
  let status;
  if (field.component === 'Input.Password' || field.type === 'password') status = 'secret';
  else if (['number', 'range', 'radio', 'checkbox', 'file'].includes(field.type.replace(/['"]/g, ''))) status = 'typed-native';
  else if (reasons.length === 0) status = 'free-text';
  else if (justification) status = 'justified';
  else status = 'UNRESOLVED';
  return { ...field, reasons, status, justification: justification ?? null };
}

// ---------------------------------------------------------------- reports

function table(rows, columns) {
  const escape = (value) => String(value ?? '').replace(/\|/g, '\\|').replace(/\r?\n/g, ' ');
  return [`| ${columns.map((c) => c[0]).join(' | ')} |`, `| ${columns.map(() => '---').join(' | ')} |`, ...rows.map((row) => `| ${columns.map((c) => escape(c[1](row))).join(' | ')} |`)].join('\n');
}

export function countBy(items, key) {
  const counts = {};
  for (const item of items) counts[item[key]] = (counts[item[key]] ?? 0) + 1;
  return counts;
}

function main() {
  const outIndex = process.argv.indexOf('--out');
  const out = outIndex >= 0 ? resolve(process.argv[outIndex + 1]) : null;
  const { parameters, parsed } = scanDescriptors();
  const descriptors = parameters.map(classifyDescriptor);
  const frontend = scanFrontend().map(classifyFrontend);
  const sites = countDefinitionSites();
  console.log(`module parameters: ${descriptors.length} parsed (${sites} definition sites, ${parsed} calls), by status`, countBy(descriptors, 'status'));
  console.log(`frontend text inputs: ${frontend.length}, by status`, countBy(frontend, 'status'));
  if (!out) return;
  mkdirSync(out, { recursive: true });
  writeFileSync(join(out, 'descriptors.json'), JSON.stringify(descriptors, null, 2));
  writeFileSync(join(out, 'frontend.json'), JSON.stringify(frontend, null, 2));
  writeFileSync(
    join(out, 'descriptors.md'),
    table(descriptors, [
      ['Module', (p) => p.module],
      ['Parameter', (p) => p.name],
      ['Label', (p) => p.displayName],
      ['Default', (p) => p.defaultValue ?? ''],
      ['Declared', (p) => (p.declaredType ?? (p.allowedValues ? 'Enum' : 'String')) + (p.allowedValues ? ` (${p.allowedValues.length} values)` : '') + (p.optionsSource ? ` [${p.optionsSource}]` : '')],
      ['Flags', (p) => p.reasons.join(', ')],
      ['Status', (p) => p.status],
      ['Reason', (p) => p.justification ?? ''],
    ]),
  );
  writeFileSync(
    join(out, 'frontend.md'),
    table(frontend, [
      ['File', (f) => `${f.file}:${f.line}`],
      ['Component', (f) => f.component],
      ['Label', (f) => f.label || f.ariaLabel || f.placeholder || f.name],
      ['Flags', (f) => f.reasons.join(', ')],
      ['Status', (f) => f.status],
      ['Reason', (f) => f.justification ?? ''],
    ]),
  );
  console.log(`written to ${out}`);
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) main();
