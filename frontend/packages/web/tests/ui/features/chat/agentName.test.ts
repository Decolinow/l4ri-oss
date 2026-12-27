import { describe, expect, it } from 'vitest';
import { agentDisplayName, registerAgentNames } from '../../../../src/utils/agentName';
import { toolLabel } from '../../../../src/utils/toolName';

describe('agentDisplayName', () => {
  it('reads the default agent in words and keeps every other name', () => {
    expect(agentDisplayName('DefaultAgent')).toBe('Assistant');
    expect(agentDisplayName('Marketing Director')).toBe('Marketing Director');
    expect(agentDisplayName(undefined)).toBe('');
  });

  it('names a delegation by the readable name of the agent', () => {
    registerAgentNames({ 'Sample Director': 'Sample art lead' });
    expect(toolLabel('delegate_to_Sample Director')).toBe('Delegate to Sample art lead');
    expect(toolLabel('delegate_to_Sample_Director')).toBe('Delegate to Sample art lead');
  });
});
