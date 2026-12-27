import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, it } from 'node:test';
import { lariBreakpoints, lariFontSizes, lariRadii } from '../../dist/design-system/tokens/tokens.js';
import { readAppStyles } from '../appStyles.mjs';

const css = readAppStyles('src').replace(/\/\*[\s\S]*?\*\//g, '');
const distinct = (pattern) => new Set([...css.matchAll(pattern)].map((match) => match[1].trim())).size;

// The counts only go down: a new value in the stylesheet is a new step of the scale that nobody asked for. Lower a ceiling
// when a migration to the variables lowers the count.
const FONT_SIZES = 36;
const RADII = 30;
const WIDTHS = 19;
const IMPORTANT = 73;

describe('stylesheet scale', () => {
  it('writes the tokens as the variables of the stylesheet', () => {
    for (const [step, size] of Object.entries(lariFontSizes)) assert.match(css, new RegExp(`--lari-font-${step}: ${size}px;`));
    for (const [step, radius] of Object.entries(lariRadii)) assert.match(css, new RegExp(`--lari-radius-${step}: ${radius}px;`));
    assert.deepEqual(Object.values(lariBreakpoints), [480, 768, 1100]);
  });

  it('adds no font size, radius, breakpoint or !important', () => {
    assert.ok(distinct(/(?<![-\w])font-size:\s*([^;}]+)/g) <= FONT_SIZES);
    assert.ok(distinct(/(?<![-\w])border-radius:\s*([^;}]+)/g) <= RADII);
    assert.ok(distinct(/\((?:max|min)-width:\s*([^)]+)\)/g) <= WIDTHS);
    assert.ok((css.match(/!important/g)?.length ?? 0) <= IMPORTANT);
  });
});

describe('stylesheet parts', () => {
  const index = readFileSync(join(process.cwd(), 'src', 'app', 'App.css'), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '');

  it('keeps App.css a list of imports, so a rule goes to the part that owns it', () => {
    const other = index.split(/\r?\n/).filter((line) => line.trim() && !/^@import '\.[^']+\.css';$/.test(line));
    assert.deepEqual(other, []);
  });
});
