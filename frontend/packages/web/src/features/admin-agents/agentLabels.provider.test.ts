import { describe, expect, it } from 'vitest';
import { providerDisplayName } from './agentLabels';

describe('providerDisplayName', () => {
  it('writes a known provider as its company does and keeps an unknown one', () => {
    expect(providerDisplayName('anthropic')).toBe('Anthropic');
    expect(providerDisplayName('OpenRouter')).toBe('OpenRouter');
    expect(providerDisplayName('my-gateway')).toBe('my-gateway');
  });
});
