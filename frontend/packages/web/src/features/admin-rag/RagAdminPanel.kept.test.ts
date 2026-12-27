import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';

const source = readFileSync(new URL('./RagAdminPanel.tsx', import.meta.url), 'utf8');

describe('a kept collection on the knowledge screen', () => {
  it('lists them apart, in a closed group that offers neither edit nor delete', () => {
    expect(source).toContain('const ownRows = collectionRows.visible.filter((collection) => !keepers.has(collection.id));');
    expect(source).toContain('items={automaticRows}');
    expect(source).toContain('canEdit={(collection) => !keepers.has(collection.id)}');
    expect(source).toContain('canDelete={(collection) => !keepers.has(collection.id)}');
  });
});
