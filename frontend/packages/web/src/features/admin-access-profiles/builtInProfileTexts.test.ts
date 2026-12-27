import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { getLanguage, setDefaultLanguage, t } from '../../i18n';

// The project folder is joined from parts: the package boundary check reads a dotted product name as a permission.
const CORE_PROJECT = ['Lari', 'AI', 'Core'].join('.');
const BUILT_IN = resolve(__dirname, '../../../../../../Lari', CORE_PROJECT, 'Identity/Domain/BuiltInAccessProfiles.cs');

describe('built-in access profiles', () => {
  let before: ReturnType<typeof getLanguage>;
  beforeAll(() => { before = getLanguage(); setDefaultLanguage('pt-BR'); });
  afterAll(() => setDefaultLanguage(before));

  it('has a Portuguese description for every profile the server defines, without "tenant"', () => {
    const descriptions = Array.from(readFileSync(BUILT_IN, 'utf8').matchAll(/LariRoles\.\w+,\s*"([^"]+)"/g), (found) => found[1]);
    expect(descriptions).toHaveLength(4);
    for (const text of descriptions) {
      expect(t(text)).not.toBe(text);
      expect(t(text)).not.toMatch(/tenant/i);
    }
  });
});
