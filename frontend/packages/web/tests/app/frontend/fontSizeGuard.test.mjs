import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  FONT_SIZE_EXCEPTIONS,
  findSmallCssFontSizes,
  findSmallInlineFontSizes,
  toPx,
} from '../../../scripts/font-size-guard.mjs';

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'src');

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

describe('minimum font size guard', () => {
  it('converts px, rem, em and clamp minimums and skips values it cannot resolve', () => {
    assert.equal(toPx('11px'), 11);
    assert.equal(toPx('0.75rem'), 12);
    assert.equal(toPx('0.7em'), 0.7 * 16);
    assert.equal(toPx('clamp(10px, 2vw, 20px)'), 10);
    assert.equal(toPx('var(--font-size-caption)'), undefined);
    assert.equal(toPx('inherit'), undefined);
    assert.equal(toPx('calc(1rem - 1px)'), undefined);
  });

  it('flags css declarations below 12px with their selector and line', () => {
    const css = [
      '.ok { font-size: 12px; }',
      '/* .commented { font-size: 8px; } */',
      '.small {',
      '  color: red;',
      '  font-size: 11px;',
      '}',
      '.rem { font-size: 0.7rem }',
      '@media (max-width: 600px) { .nested { font-size: 9px !important; } }',
      '.token { font-size: var(--font-size-caption); }',
    ].join('\n');
    assert.deepEqual(
      findSmallCssFontSizes(css).map(({ line, selector, value }) => [line, selector, value]),
      [[5, '.small', '11px'], [7, '.rem', '0.7rem'], [8, '.nested', '9px !important']],
    );
  });

  it('honours documented exceptions by file and selector', () => {
    const css = '.badge { font-size: 9px; }';
    const exceptions = [{ file: 'a.css', selector: '.badge', reason: 'numeric counter glyph' }];
    assert.equal(findSmallCssFontSizes(css, { file: 'a.css', exceptions }).length, 0);
    assert.equal(findSmallCssFontSizes(css, { file: 'b.css', exceptions }).length, 1);
  });

  it('flags numeric inline fontSize styles below 12px', () => {
    const source = [
      'const a = { fontSize: 11 };',
      "const b = { fontSize: '10px' };",
      'const c = { fontSize: 12 };',
      "const d = { fontSize: 'inherit' };",
    ].join('\n');
    assert.deepEqual(findSmallInlineFontSizes(source).map(({ line }) => line), [1, 2]);
  });

  it('documents every exception with a reason', () => {
    for (const entry of FONT_SIZE_EXCEPTIONS) {
      assert.ok(entry.file && entry.selector && entry.reason);
    }
  });

  it('finds no text below 12px in the package css or inline styles', () => {
    const offences = walk(sourceRoot).flatMap((file) => {
      const relative = path.relative(sourceRoot, file).split(path.sep).join('/');
      const text = () => fs.readFileSync(file, 'utf8');
      if (file.endsWith('.css')) {
        return findSmallCssFontSizes(text(), { file: relative })
          .map((o) => `${relative}:${o.line} ${o.selector} font-size: ${o.value}`);
      }
      if (/\.(tsx|ts|jsx)$/.test(file)) {
        return findSmallInlineFontSizes(text()).map((o) => `${relative}:${o.line} ${o.value}`);
      }
      return [];
    });
    assert.deepEqual(offences, []);
  });
});
