import fs from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readAppStyles } from '../../appStyles.mjs';

const read = (file: string) => fs.readFileSync(path.resolve(__dirname, '../../../src', file), 'utf8').replace(/\r\n/g, '\n').replace(/\/\*[\s\S]*?\*\//g, '');
const css = readAppStyles().replace(/\r\n/g, '\n').replace(/\/\*[\s\S]*?\*\//g, '');
const tabsCss = read('design-system/components/LariTabs.css');

const TOUCH = '@media (pointer: coarse), (max-width: 768px) {';

/** The body of the block that opens at `start` (balanced braces). */
function balanced(source: string, start: number): string {
  let depth = 0;
  for (let i = source.indexOf('{', start); i < source.length; i += 1) {
    if (source[i] === '{') depth += 1;
    if (source[i] === '}' && --depth === 0) return source.slice(source.indexOf('{', start) + 1, i);
  }
  return '';
}

function touchBlocks(source: string): string[] {
  const blocks: string[] = [];
  for (let at = source.indexOf(TOUCH); at >= 0; at = source.indexOf(TOUCH, at + 1)) blocks.push(balanced(source, at));
  return blocks;
}

function rule(block: string, selector: string): string {
  const parts = block.split('}');
  for (const part of parts) {
    const [head, body] = part.split('{');
    if (body !== undefined && head.trim() === selector) return body;
  }
  return '';
}

describe('shared 44 px touch targets at tablet widths', () => {
  const shared = touchBlocks(css).find((block) => block.includes('.lari-copy-chip .ant-btn')) ?? '';

  it('lives only inside the coarse-pointer / 768 px query, so desktop sizes are unchanged', () => {
    expect(shared).not.toBe('');
    expect(css.replace(shared, '')).not.toMatch(/\.lari-copy-chip \.ant-btn|\.ant-input-number-handler-wrap/);
  });

  it('copy buttons of an id chip', () => {
    const body = rule(shared, '.lari-copy-chip .ant-btn');
    expect(body).toMatch(/min-width:\s*var\(--lari-touch-target\)/);
    expect(body).toMatch(/min-height:\s*var\(--lari-touch-target\)/);
  });

  it('pagination items, arrows and jumpers', () => {
    const selectors = ['item', 'prev', 'next', 'jump-prev', 'jump-next', 'item-link'].map((name) => `.ant-pagination .ant-pagination-${name}`);
    const group = shared.slice(shared.indexOf(selectors[0]));
    for (const selector of selectors) expect(group.slice(0, group.indexOf('{'))).toContain(selector);
    const body = group.slice(group.indexOf('{'), group.indexOf('}'));
    expect(body).toMatch(/min-width:\s*var\(--lari-touch-target\)/);
    expect(body).toMatch(/height:\s*var\(--lari-touch-target\)/);
  });

  it('the account button and the Rename and Delete buttons of a conversation row', () => {
    const body = rule(shared, ['.user-menu__trigger,', '  .session-item__rename,', '  .session-item__delete'].join('\n'));
    expect(body).toMatch(/min-width:\s*var\(--lari-touch-target\)/);
    expect(body).toMatch(/min-height:\s*var\(--lari-touch-target\)/);
    expect(rule(shared, ['.session-item__rename,', '  .session-item__delete'].join('\n'))).toMatch(/opacity:\s*1/);
  });

  it('breadcrumb links of the page header', () => {
    const body = rule(shared, '.lari-page-header__breadcrumb a');
    expect(body).toMatch(/min-width:\s*var\(--lari-touch-target\)/);
    expect(body).toMatch(/min-height:\s*var\(--lari-touch-target\)/);
  });

  it('small buttons (Copy, Full, Review, Open parent run) and the labelled actions of a row', () => {
    const body = rule(shared, ['.ant-btn.ant-btn-sm,', '  .lari-row-actions .ant-btn'].join('\n'));
    expect(body).toMatch(/min-height:\s*var\(--lari-touch-target\)/);
    const icon = rule(shared, ['.ant-btn.ant-btn-sm,', '  .lari-row-actions .ant-btn.ant-btn-icon-only'].join('\n'));
    expect(icon).toMatch(/min-width:\s*var\(--lari-touch-target\)/);
  });

  it('a switch keeps its look and gets a 44 px square of hit area around it', () => {
    const body = rule(shared, '.ant-switch::after');
    expect(body).toMatch(/height:\s*var\(--lari-touch-target\)/);
    expect(body).toMatch(/width:\s*max\(100%,\s*var\(--lari-touch-target\)\)/);
    expect(body).toMatch(/position:\s*absolute/);
  });

  it('number-input steppers are 44 x 44 px buttons side by side', () => {
    expect(rule(shared, '.ant-input-number')).toMatch(/min-height:\s*var\(--lari-touch-target\)/);
    expect(rule(shared, '.ant-input-number .ant-input-number-handler-wrap')).toMatch(/flex-direction:\s*row-reverse/);
    const handler = rule(shared, '.ant-input-number .ant-input-number-handler');
    expect(handler).toMatch(/width:\s*var\(--lari-touch-target\)/);
    expect(handler).toMatch(/min-height:\s*var\(--lari-touch-target\)/);
    expect(rule(shared, '.ant-input-number .ant-input-number-input')).toMatch(/padding-inline-end:\s*calc\(var\(--lari-touch-target\) \* 2\)/);
  });

  it('primary tab strips are 44 px at tablet widths (they were phone-only and 40 px)', () => {
    expect(css).not.toMatch(/@media \(max-width: 575px\)\s*\{\s*\.ant-tabs-tab/);
    const block = touchBlocks(css).find((candidate) => candidate.includes('.ant-tabs-nav-more')) ?? '';
    expect(block).toMatch(/\.ant-tabs-tab,\s*\.ant-tabs-nav-more\s*\{\s*min-height:\s*var\(--lari-touch-target, 44px\)/);
  });

  it('LariTabs primary and secondary tabs are 44 px, after the phone rule so they win', () => {
    const block = touchBlocks(tabsCss)[0] ?? '';
    expect(block).toContain('.lari-tabs-root--secondary > .ant-tabs > .ant-tabs-nav .ant-tabs-tab');
    expect(block).toMatch(/min-height:\s*var\(--lari-touch-target, 44px\)/);
    expect(tabsCss.indexOf(TOUCH)).toBeGreaterThan(tabsCss.indexOf('@media (max-width: 575px)'));
  });
});
