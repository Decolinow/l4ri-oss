import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

/** Internal names the screens do not show, with the common word used instead. */
const TERMS: Array<[RegExp, string]> = [
  [/(?<![{.:])\btenants?\b(?![}])/i, 'organization'],
  [/(?<![{.:/])\bhosts?\b(?! names?\b)(?![}:])/i, 'server'],
];

describe('screen terms', () => {
  it('has no internal name in a text of the screens', () => {
    const folder = join(__dirname, '../../../src/i18n/pt-BR');
    // The server* and builtInCatalog files are keyed by what the server writes, so they follow the server.
    const keys = readdirSync(folder)
      .filter((name) => !name.startsWith('server') && name !== 'builtInCatalog.ts')
      .flatMap((name) => Array.from(readFileSync(join(folder, name), 'utf8').matchAll(/^\s*(?:'((?:\\.|[^'\\\n])*)'|"((?:\\.|[^"\\\n])*)")\s*:/gm))
      .map((found) => found[1] ?? found[2]));
    expect(keys.length).toBeGreaterThan(500);
    expect(TERMS.flatMap(([term, word]) => keys.filter((key) => term.test(key)).map((key) => `"${key}": say "${word}"`))).toEqual([]);
  });
});
