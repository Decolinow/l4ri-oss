import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { PT_BR } from '../../../src/i18n/pt-BR';

const ROOT = resolve(__dirname, '../../../../../../Lari');
const SOURCES = [
  'Lari.AI.Runtime/Skills/Application/BuiltInSkillDefinitions.cs',
  'Lari.AI.Runtime/Prompts/Application/PromptModuleSeeds.cs',
  'Lari.AI.Core/Placeholders/Domain/PlaceholderValidation.cs',
  'Lari.AI.Runtime/Placeholders/Application/AgentSkillIndexPlaceholderProvider.cs',
  'Lari.AI.Runtime/Placeholders/Application/DefaultAgentRoutingPlaceholderProvider.cs',
];

/** Every display name and description the framework seeds or declares in these files. */
function serverTexts(): string[] {
  return SOURCES.flatMap((file) => {
    const found = Array.from(readFileSync(resolve(ROOT, file), 'utf8').matchAll(/\b(?:DisplayName|Description) = "((?:[^"\\]|\\.)*)"/g))
      .map((match) => match[1].replace(/\\"/g, '"'));
    expect(found.length, file).toBeGreaterThan(0);
    return found;
  });
}

describe('built-in catalogue translation', () => {
  it('has a Portuguese text for every built-in skill, instruction and placeholder', () => {
    expect(serverTexts().filter((text) => !(text in PT_BR))).toEqual([]);
  });

  it('does not say tenant or host in Portuguese', () => {
    const wrong = serverTexts().map((text) => String(PT_BR[text] ?? '')).filter((text) => /\b(tenants?|hosts?)\b/i.test(text));
    expect(wrong).toEqual([]);
  });
});
