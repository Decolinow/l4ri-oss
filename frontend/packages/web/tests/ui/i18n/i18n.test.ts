import { readdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import ts from 'typescript';
import { afterEach, describe, expect, it } from 'vitest';
import { resetPreferences, updatePreferences } from '../../../src/app/preferences/userPreferences';
import { registerMessages, t, tn, type LariMessage } from '../../../src/i18n';
import { PT_BR, PT_BR_AREAS } from '../../../src/i18n/pt-BR';

const SOURCE = resolve(__dirname, '../../../src');

const files = (folder: string): string[] =>
  readdirSync(folder, { withFileTypes: true }).flatMap((entry) => {
    const path = join(folder, entry.name);
    if (entry.isDirectory()) return entry.name === 'i18n' ? [] : files(path);
    return /\.tsx?$/.test(entry.name) ? [path] : [];
  });

/** Every literal text passed to `t` and `msg` (first argument) and to `tn` (the plural text). */
function usedKeys(): Map<string, string> {
  const keys = new Map<string, string>();
  for (const file of files(SOURCE)) {
    const source = ts.createSourceFile(file, readFileSync(file, 'utf8'), ts.ScriptTarget.Latest, true);
    const visit = (node: ts.Node) => {
      if (ts.isCallExpression(node) && ts.isIdentifier(node.expression)) {
        const name = node.expression.text;
        const argument = name === 't' || name === 'msg' ? node.arguments[0] : name === 'tn' ? node.arguments[2] : undefined;
        if (argument && ts.isStringLiteralLike(argument)) keys.set(argument.text, file);
      }
      ts.forEachChild(node, visit);
    };
    visit(source);
  }
  return keys;
}

const placeholders = (text: string) => [...new Set(text.match(/\{\w+\}/g) ?? [])];
const forms = (message: LariMessage) => (typeof message === 'string' ? [message] : [message.one, message.other]);

describe('translation', () => {
  afterEach(() => resetPreferences());

  it('has a Portuguese text for every text the screens show', () => {
    const missing = [...usedKeys()].filter(([key]) => !(key in PT_BR)).map(([key, file]) => `${key}  (${file})`);
    expect(missing).toEqual([]);
  });

  it('uses only the placeholders of the English text', () => {
    const wrong = Object.entries(PT_BR).filter(([key, message]) =>
      forms(message).some((form) => placeholders(form).some((name) => name !== '{count}' && !placeholders(key).includes(name))));
    expect(wrong.map(([key]) => key)).toEqual([]);
  });

  it('gives one English text one translation', () => {
    const seen = new Map<string, string>();
    const conflicts: string[] = [];
    for (const area of PT_BR_AREAS) {
      for (const [key, message] of Object.entries(area)) {
        const value = JSON.stringify(message);
        if (seen.has(key) && seen.get(key) !== value) conflicts.push(key);
        seen.set(key, value);
      }
    }
    expect(conflicts).toEqual([]);
  });

  it('interpolates, chooses the plural form and takes module texts', () => {
    registerMessages('pt-BR', { 'Hello {name}': 'Olá, {name}', '{count} videos': { one: '{count} vídeo', other: '{count} vídeos' } });
    expect(t('Hello {name}', { name: 'Ana' })).toBe('Hello Ana');
    expect(tn(1, '{count} video', '{count} videos')).toBe('1 video');
    updatePreferences({ language: 'pt-BR' });
    expect(t('Hello {name}', { name: 'Ana' })).toBe('Olá, Ana');
    expect(tn(1, '{count} video', '{count} videos')).toBe('1 vídeo');
    expect(tn(1500, '{count} video', '{count} videos')).toBe('1.500 vídeos');
    expect(tn(0, '{count} video', '{count} videos')).toBe('0 vídeos');
    expect(t('A text nobody translated')).toBe('A text nobody translated');
  });
});
