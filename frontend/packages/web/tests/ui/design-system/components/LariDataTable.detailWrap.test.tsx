import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { readAppStyles } from '../../../appStyles.mjs';

describe('detail values of a table row', () => {
  it('gives a value its own line rather than one letter per line beside a long label', () => {
    const css = readAppStyles('src');
    expect(css).toMatch(/\.lari-dt-fields__pair \{[^}]*flex-wrap: wrap;/);
    expect(css).toMatch(/\.lari-dt-fields__pair > dd \{[^}]*flex: 1 1 8rem;/);
  });
});
