import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { readStylesheet } from '../../../appStyles.mjs';

describe('table name column', () => {
  it('never breaks a name inside a word', () => {
    const css = readStylesheet(resolve(__dirname, '../../../../src/app/App.css'));
    expect(css).toMatch(/\.lari-dt-table td \.lari-dt-title__line--rich \{\s*overflow-wrap: break-word;/);
  });
});
