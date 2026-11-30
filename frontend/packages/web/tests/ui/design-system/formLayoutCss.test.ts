import fs from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

const css = fs.readFileSync(path.resolve(__dirname, '../../../src/app/App.css'), 'utf8').replace(/\r\n/g, '\n');

/** The rule block for a selector, or '' when it is not declared. */
function block(selector: string): string {
  const start = css.indexOf(`${selector} {`);
  if (start < 0) return '';
  return css.slice(start, css.indexOf('}', start) + 1);
}

/** The text of every media query declared as `@media (<query>) {`, each up to its closing brace at column 0. */
function media(query: string): string {
  const header = `@media (${query}) {`;
  const blocks: string[] = [];
  for (let start = css.indexOf(header); start >= 0; start = css.indexOf(header, start + header.length)) {
    blocks.push(css.slice(start, css.indexOf('\n}\n', start) + 3));
  }
  return blocks.join('\n');
}

describe('form layout stylesheet', () => {
  it('derives every control height from the density token, never a literal', () => {
    for (const selector of [
      '.lari-form-control:not(textarea)',
      '.lari-form-toggle',
      '.lari-multi-select.ant-select-multiple .ant-select-selector',
    ]) {
      expect(block(selector), selector).toContain('min-height: var(--ant-control-height)');
    }
    expect(block('.lari-form-toggle')).not.toMatch(/min-height:\s*\d+px/);
  });

  it('gives the auto grid an intrinsic minimum column width that never exceeds the container', () => {
    expect(block('.lari-form-grid--columns-auto')).toContain('repeat(auto-fill, minmax(min(13rem, 100%), 1fr))');
    expect(block('.lari-form-grid')).toContain('align-items: start');
  });

  it('keeps a multi-select wide enough for its placeholder or one tag', () => {
    expect(block('.lari-multi-select.ant-select')).toContain('min-width: min(12rem, 100%)');
  });

  it('narrows 4 and 3 columns on tablets and every grid to one column on a phone', () => {
    expect(media('max-width: 992px')).toContain('.lari-form-grid--columns-4');
    expect(media('max-width: 768px')).toContain('.lari-form-grid--columns-3');
    const phone = media('max-width: 576px');
    expect(phone).toContain('.lari-form-grid {');
    expect(phone).toContain('grid-template-columns: minmax(0, 1fr)');
  });

  it('right-aligns the footer actions and moves the reason above them on a phone', () => {
    expect(block('.lari-form-footer__actions')).toContain('justify-content: flex-end');
    expect(block('.lari-form-footer__reason')).toContain('text-align: end');
    const phoneFooter = css.slice(css.indexOf('@media (max-width: 576px) {\n  .lari-form-footer__reason'));
    expect(phoneFooter).toContain('order: -1');
    expect(phoneFooter).toContain('flex-basis: 100%');
  });

  it('does not restyle the inner inputs of antd controls with element selectors', () => {
    // These legacy selectors boxed the search input of every multi-select (the tiny "S" box) and shrank number inputs.
    for (const legacy of [
      '.integration-policy',
      '.admin-form-grid',
      '.budget-form',
      '.mcp-tool-card__access',
      '.rag-search__field',
      '.parameter-row input',
      '.header-row input',
    ]) {
      expect(css, legacy).not.toContain(legacy);
    }
  });
});
