import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { readStylesheet } from '../../appStyles.mjs';

const css = readStylesheet(resolve(__dirname, '../../../src/app/App.css')).replace(/\r\n/g, '\n');

describe('record row wrapping', () => {
  it('keeps a badge on one line and lets number fields with words wrap', () => {
    expect(css).toContain('.lari-dt-row .lari-dt-chip-label {\n  white-space: nowrap;');
    expect(css).not.toContain('.lari-dt-row__pair--number dd {\n  font-variant-numeric: tabular-nums;\n  white-space: nowrap;');
  });

  it('lets the approval request shrink to its column', () => {
    expect(css).toContain('.lari-dt-rows .approvals-request {\n  min-width: 0;');
  });
});
