import { readdirSync, readFileSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { expect, test } from 'vitest';

// What keeps the first load small: catalogs, screens and administration panels are downloaded on demand.
const source = resolve(process.cwd(), 'src');

const files = (directory: string): string[] => readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
  const path = join(directory, entry.name);
  return entry.isDirectory() ? files(path) : [path];
});

const staticImports = (file: string): string[] => [...readFileSync(file, 'utf8')
  .matchAll(/^(?:import|export)\s(?!type\s)(?:[^;'"]*?\sfrom\s)?['"]([^'"]+)['"]/gm)].map((match) => match[1]);

test('only the i18n folder imports the Portuguese catalog, and it does so on demand', () => {
  const offences = files(source)
    .filter((file) => /\.tsx?$/.test(file) && !/\.test\.tsx?$/.test(file))
    .filter((file) => !relative(source, file).startsWith('i18n'))
    .filter((file) => staticImports(file).some((path) => path.includes('i18n/pt-BR')));
  expect(offences.map((file) => relative(source, file))).toEqual([]);
  expect(staticImports(join(source, 'i18n', 'index.ts')).filter((path) => path.includes('pt-BR'))).toEqual([]);
});

test('the module definitions import no screen statically', () => {
  for (const name of ['coreFrontendModule.tsx', 'adminFrontendModule.tsx']) {
    const screens = staticImports(join(source, 'app', 'frontend', name))
      .filter((path) => /\/pages\/|\/features\/.*Page$/.test(path));
    expect(screens, name).toEqual([]);
  }
});

test('the administration imports at most three of its panels statically', () => {
  const panels = staticImports(join(source, 'pages', 'AdminPage', 'AdminPageContent.tsx'))
    .filter((path) => path.includes('features/admin-'));
  expect(panels.length).toBeLessThanOrEqual(3);
});
