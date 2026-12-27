import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'src');

// Internal words a person does not use: say organization (or workspace) and server.
const JARGON = /\b(tenants?|hosts?)\b(?! names?\b)/i;

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

/** Placeholders and permission or setting ids are not read as words. */
const words = (text) => text.replace(/\{\w+\}/g, '').replace(/\b\w+(\.\w+)+\b/g, '');

/** The texts a screen shows: the literals of t()/msg() and the values of the Portuguese catalogs. */
function shownTexts(file) {
  const source = fs.readFileSync(file, 'utf8');
  const catalog = file.includes(`${path.sep}i18n${path.sep}pt-BR${path.sep}`);
  const pattern = catalog ? /^\s*(?:'(?:[^'\\]|\\.)*'|\w+):\s*'((?:[^'\\]|\\.)*)'/gm : /\b(?:t|msg)\(\s*'((?:[^'\\]|\\.)*)'/g;
  return Array.from(source.matchAll(pattern), (match) => match[1]);
}

describe('jargon guard', () => {
  it('keeps internal words off the screens', () => {
    const offences = walk(sourceRoot)
      .filter((file) => /\.tsx?$/.test(file))
      .flatMap((file) => shownTexts(file)
        .filter((text) => JARGON.test(words(text)))
        .map((text) => `${path.relative(sourceRoot, file).split(path.sep).join('/')}: ${text}`));
    assert.deepEqual(offences, []);
  });
});
