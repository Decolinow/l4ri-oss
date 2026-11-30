import { describe, expect, it } from 'vitest';
import { formatToolAnnotation } from '../../../../dist/features/chat/AgentActionGroupView.js';

describe('formatToolAnnotation', () => {
  it('fills placeholders from the JSON arguments', () => {
    expect(formatToolAnnotation('Searching ${collection} for ${query}', JSON.stringify({ collection: 'docs', query: 'budgets' })))
      .toBe('Searching docs for budgets');
    expect(formatToolAnnotation('Reading {{path}}', JSON.stringify({ path: 'a.txt' }))).toBe('Reading a.txt');
  });

  it('drops a label whose placeholder has no value, so the caller falls back to the tool name', () => {
    // A call that failed argument validation reports the template and arguments without the required value.
    expect(formatToolAnnotation('Searching the knowledge base for ${query}', '{}')).toBeUndefined();
    expect(formatToolAnnotation('Searching the knowledge base for ${query}', '')).toBeUndefined();
    expect(formatToolAnnotation('Searching for ${query}', JSON.stringify({ query: '  ' }))).toBeUndefined();
    expect(formatToolAnnotation('Searching for ${query}', JSON.stringify({ query: { nested: 1 } }))).toBeUndefined();
  });

  it('prefers the label the runtime rendered', () => {
    expect(formatToolAnnotation('Searching for ${query}', '{}', 'Searching for budgets')).toBe('Searching for budgets');
  });

  it('returns undefined for a blank template and keeps a template without placeholders', () => {
    expect(formatToolAnnotation(undefined, '{}')).toBeUndefined();
    expect(formatToolAnnotation('  ', '{}')).toBeUndefined();
    expect(formatToolAnnotation('Reading the clock', '{}')).toBe('Reading the clock');
  });
});
