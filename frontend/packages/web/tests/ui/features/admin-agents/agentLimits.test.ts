import { describe, it, expect } from 'vitest';
import { agentFieldProblems, asAgentLimits } from '../../../../dist/features/admin-agents/agentLimits.js';
import { emptyAgent } from '../../../../dist/features/admin-agents/agentDraft.js';

const limits = {
  maxNameLength: 120, maxDescriptionLength: 1000, maxSystemPromptLength: 100000,
  maxOutputTokens: 1000000, maxIterations: 100, maxToolCalls: 100,
};

describe('agent field problems', () => {
  it('reports an out-of-range value and leaves it as typed', () => {
    const draft = { ...emptyAgent, temperature: 5, maxIterations: 500, maxToolCalls: 0 };
    const problems = agentFieldProblems(draft, emptyAgent, limits, false);
    expect(Object.keys(problems).sort()).toEqual(['maxIterations', 'maxToolCalls', 'temperature']);
    expect(draft.maxIterations).toBe(500);
  });

  it('does not judge a long value that was stored before the ceiling', () => {
    const stored = { ...emptyAgent, systemPrompt: 'p'.repeat(100001) };
    expect(agentFieldProblems(stored, stored, limits, false)).toEqual({});
    expect(agentFieldProblems({ ...stored, systemPrompt: `${stored.systemPrompt}p` }, stored, limits, false).systemPrompt).toBeTruthy();
  });

  it('reads the limits only from an answer that has them', () => {
    expect(asAgentLimits([])).toBeNull();
    expect(asAgentLimits(limits)).toEqual(limits);
  });
});
