import fs from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';

const featuresRoot = path.resolve(__dirname, '../../../src/features');

function sourceFiles(directory: string): string[] {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    if (entry.isDirectory()) return sourceFiles(entryPath);
    return entry.name.endsWith('.tsx') ? [entryPath] : [];
  });
}

describe('feature forms use the shared form components', () => {
  const files = sourceFiles(featuresRoot).map((file) => ({ file, text: fs.readFileSync(file, 'utf8') }));

  it('never wraps a form checkbox in a <label>', () => {
    const offenders = files
      .filter(({ text }) => /<label\b[^>]*>\s*(<span>[^<]*<\/span>\s*)?<(Lari)?FormCheckbox/.test(text))
      .map(({ file }) => path.relative(featuresRoot, file));
    expect(offenders).toEqual([]);
  });

  it('uses no label-over-span field markup in the migrated screens', () => {
    const migrated = [
      'admin-agents', 'admin-settings', 'admin-users', 'admin-tenants', 'admin-budgets', 'admin-skills',
      'admin-secrets', 'admin-placeholders', 'admin-memory-policy', 'admin-pricing', 'admin-integrations', 'admin-rag',
    ];
    const offenders = files
      .filter(({ file }) => migrated.some((folder) => file.includes(`${path.sep}${folder}${path.sep}`)))
      .filter(({ text }) => /<label\b[^>]*>\s*<span>/.test(text) || /className="admin-form-grid/.test(text))
      .map(({ file }) => path.relative(featuresRoot, file));
    expect(offenders).toEqual([]);
  });
});
