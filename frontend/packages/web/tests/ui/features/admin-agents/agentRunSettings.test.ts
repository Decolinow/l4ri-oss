import { describe, it, expect } from 'vitest';
import { buildRunLimitFields, runLimitProblem } from '../../../../dist/features/admin-agents/agentRunSettings.js';
import { buildToolLimitFields, toolLimitProblem } from '../../../../dist/features/admin-agents/agentRunSettings.js';
import { moduleLabel } from '../../../../dist/features/admin-agents/moduleNames.js';
import { permissionLabel } from '../../../../dist/features/admin/accessControl.js';
import { testResult } from '../../../../dist/features/admin-agents/AgentTestDialog.js';

describe('agent run limits', () => {
  it('sends only what changed and clears an emptied value', () => {
    expect(buildRunLimitFields(
      { maxRunSeconds: 60, maxRunCostUsd: null, maxDelegationDepth: 2 },
      { maxRunSeconds: null, maxRunCostUsd: 1, maxDelegationDepth: 2 },
    )).toEqual({ maxRunSeconds: 60, clearMaxRunCostUsd: true });
  });

  it('accepts an empty value and refuses one out of range', () => {
    expect(runLimitProblem('maxRunSeconds', null)).toBeUndefined();
    expect(runLimitProblem('maxDelegationDepth', 0)).toBeUndefined();
    expect(runLimitProblem('maxRunSeconds', 5)).toBeDefined();
    expect(runLimitProblem('maxToolCalls', 1.5)).toBeDefined();
  });
});

describe('agent test run', () => {
  it('reads the answer, the tools and the cost from the events', () => {
    const event = (type: string, data?: unknown, message = '') =>
      ({ type, data, message, sequence: 1, runId: 'r', tenantId: 't', timestamp: '' }) as never;
    const result = testResult([
      event('ToolCallStarted', { toolName: 'search' }),
      event('UsageRecorded', { estimatedCost: 0.5, currency: 'USD' }),
      event('RunCompleted', { output: 'Done.' }),
    ]);
    expect(result).toMatchObject({ ended: true, failure: null, output: 'Done.', tools: ['search'], costUsd: 0.5 });
  });
});

describe('agent tool limits', () => {
  const limit = { toolName: 'web_search', maxCalls: 2, timeoutSeconds: null };

  it('sends tool limits only when changed, and an empty list to remove them', () => {
    expect(buildToolLimitFields([limit], [limit])).toEqual({});
    expect(buildToolLimitFields([limit], [])).toEqual({ toolLimits: [limit] });
    expect(buildToolLimitFields([], [limit])).toEqual({ toolLimits: [] });
    expect(buildToolLimitFields([{ ...limit, maxCalls: null }], [])).toEqual({});
  });

  it('refuses a tool limit out of range and keeps an unknown module name', () => {
    expect(toolLimitProblem('maxCalls', 0)).toBeUndefined();
    expect(toolLimitProblem('timeoutSeconds', 601)).toBeDefined();
    expect(moduleLabel('acme-tools', 'Acme Tools')).toBe('Acme Tools');
    expect(permissionLabel('enterprise.crm.read')).toBe('CRM: view');
  });
});
