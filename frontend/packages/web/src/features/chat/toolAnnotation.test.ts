import { describe, expect, it } from 'vitest';
import { registerAgentNames } from '../../utils/agentName';
import { formatToolAnnotation } from './toolAnnotation';

describe('formatToolAnnotation words for a person', () => {
  it('does not show the stored name of an attachment', () => {
    const args = JSON.stringify({ filePath: 'uploads/c1/01a2a72848d17b0c9a3e5f1122334455.extracted.txt' });
    expect(formatToolAnnotation('Reading file ${filePath}', args)).toBe('Reading the attached file');
    expect(formatToolAnnotation('Searching in ${filePath}', args)).toBe('Searching in attached file');
  });

  it('keeps the name of any other file', () => {
    expect(formatToolAnnotation('Reading file ${filePath}', JSON.stringify({ filePath: 'notes.txt' }))).toBe('Reading file notes.txt');
  });

  it('names an agent as registered', () => {
    registerAgentNames({ 'Stored Agent': 'Readable agent' });
    expect(formatToolAnnotation('Delegating to ${agent}', JSON.stringify({ agent: 'Stored Agent' }))).toBe('Delegating to Readable agent');
  });
});
