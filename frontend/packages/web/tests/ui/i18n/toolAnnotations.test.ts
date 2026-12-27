import { promises, readdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { formatToolAnnotation } from '../../../src/features/chat/toolAnnotation';
import { getLanguage, setDefaultLanguage } from '../../../src/i18n';
import { PT_BR } from '../../../src/i18n/pt-BR';

const SERVER = resolve(__dirname, '../../../../../../Lari');

const sources = (folder: string): string[] =>
  readdirSync(folder, { withFileTypes: true }).flatMap((entry) => {
    const path = join(folder, entry.name);
    if (entry.isDirectory()) return /^(bin|obj|node_modules)$|Tests$/.test(entry.name) ? [] : sources(path);
    return entry.name.endsWith('.cs') ? [path] : [];
  });

describe('tool activity labels', () => {
  const before = getLanguage();
  afterEach(() => setDefaultLanguage(before));

  it('have a Portuguese text for every label written in the server code', async () => {
    const files = sources(SERVER);
    const labels: string[] = [];
    // Read in batches: far faster than one by one on a slow mount, and below the open-file limit.
    for (let start = 0; start < files.length; start += 256) {
      const texts = await Promise.all(files.slice(start, start + 256).map((file) => promises.readFile(file, 'utf8')));
      texts.forEach((text) => Array.from(text.matchAll(/\bAnnotation = "([^"]+)"/g), (match) => labels.push(match[1])));
    }
    expect(labels.length).toBeGreaterThan(0);
    expect(labels.filter((label) => !(label in PT_BR))).toEqual([]);
  });

  it('keep the placeholders of the English text', () => {
    const names = (text: string) => (text.match(/\$\{[\w.-]+\}/g) ?? []).sort();
    const wrong = Object.entries(PT_BR).filter(([key, value]) => key.includes('${') && String(names(key)) !== String(names(String(value))));
    expect(wrong).toEqual([]);
  });

  it('are shown in the language of the user, even when the server sent the English sentence', () => {
    setDefaultLanguage('pt-BR');
    expect(formatToolAnnotation('Fetching ${url}', '{"url":"a.example"}', 'Fetching a.example')).toBe('Buscando a.example');
    expect(formatToolAnnotation('Analyzing images (${imageIds.count})', '{"imageIds":["a","b"]}')).toBe('Analisando imagens (2)');
    // Without the values here, the server's sentence is better than none.
    expect(formatToolAnnotation('Fetching ${url}', '', 'Fetching a.example')).toBe('Fetching a.example');
    expect(formatToolAnnotation('Looking up ${id}', '{"id":1}', 'Looking up 1')).toBe('Looking up 1');
    setDefaultLanguage('en-US');
    expect(formatToolAnnotation('Fetching ${url}', '{"url":"a.example"}')).toBe('Fetching a.example');
  });
});
