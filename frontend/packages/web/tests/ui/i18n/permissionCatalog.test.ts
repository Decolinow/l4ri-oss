import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { PT_BR } from '../../../src/i18n/pt-BR';

const CATALOG = resolve(__dirname, '../../../../../../Lari/Lari.AI.Core/Identity/Domain/LariPermissionCatalog.cs');
const TEXT = '"((?:[^"\\\\]|\\\\.)*)"';

/** Every area label and permission label and description the server's catalogue declares. */
function serverTexts(): string[] {
  const source = readFileSync(CATALOG, 'utf8');
  const areas = Array.from(source.matchAll(new RegExp(`new\\(\\w+Area, ${TEXT}, \\d+\\)`, 'g'))).map((match) => match[1]);
  const permissions = Array.from(source.matchAll(new RegExp(`new\\(LariPermissions\\.\\w+, \\w+Area, ${TEXT}, ${TEXT}`, 'g')))
    .flatMap((match) => [match[1], match[2]]);
  expect(areas.length).toBeGreaterThan(0);
  expect(permissions.length).toBe(2 * (source.match(/new\(LariPermissions\./g)?.length ?? 0));
  return [...areas, ...permissions].map((text) => text.replace(/\\"/g, '"'));
}

describe('permission catalogue translation', () => {
  it('has a Portuguese text for every area, permission label and description of the server', () => {
    expect(serverTexts().filter((text) => !(text in PT_BR))).toEqual([]);
  });

  it('does not say tenant or host in Portuguese', () => {
    const wrong = serverTexts().map((text) => String(PT_BR[text] ?? '')).filter((text) => /\b(tenants?|hosts?)\b/i.test(text));
    expect(wrong).toEqual([]);
  });
});
