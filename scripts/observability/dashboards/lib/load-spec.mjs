// Reads a dashboard definition file (src/*.data.libsonnet) from Node without a jsonnet evaluator.
//
// The definition files are pure data: one object literal made of objects, arrays, strings, numbers, booleans and null, written in the
// subset that jsonnet and JavaScript read the same way (unquoted keys, single-quoted strings, trailing commas, // comments). The
// jsonnet library turns them into Grafana JSON; Node only reads them for the checks and the tests. A file that uses a function call,
// an import or any other jsonnet feature is refused here, so the two readers can never disagree about what a file means.
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { runInNewContext } from 'node:vm';

export function stripCommentsAndStrings(text) {
  let out = '';
  for (let i = 0; i < text.length; i++) {
    const char = text[i];
    if (char === '/' && text[i + 1] === '/') {
      while (i < text.length && text[i] !== '\n') i++;
      out += '\n';
    } else if (char === "'" || char === '"') {
      const quote = char;
      i++;
      while (i < text.length && text[i] !== quote) {
        if (text[i] === '\\') i++;
        i++;
      }
      out += '""';
    } else out += char;
  }
  return out;
}

export function loadSpec(path) {
  const text = readFileSync(path, 'utf8');
  const code = stripCommentsAndStrings(text);
  if (/[()]|\bimport\b|\blocal\b|\bfunction\b|\bstd\b/.test(code)) {
    throw new Error(`${path}: a definition file is data only (no calls, imports, locals or functions)`);
  }
  const value = runInNewContext(`(${text}\n)`, Object.create(null), { timeout: 1000 });
  return JSON.parse(JSON.stringify(value));
}

export function loadAllSpecs(directory) {
  return readdirSync(directory)
    .filter((name) => name.endsWith('.data.libsonnet'))
    .sort()
    .map((name) => ({ file: name, path: join(directory, name), spec: loadSpec(join(directory, name)) }));
}
