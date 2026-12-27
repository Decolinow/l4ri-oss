import { describe, expect, it } from 'vitest';
import { actionTitle, answeredRequest, isNotDone, saysNotDone } from '../../../../dist/features/trace/runOutcome.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';
import type { TraceStep } from '../../../../dist/types/trace.js';

const step = (sequence: number, type: AgentRunEventType, data: Record<string, unknown> = {}, toolCallId = 'c1'): TraceStep => ({
  id: String(sequence), type, sequence, timestamp: '2026-01-01T00:00:00Z', outcome: 'info', title: '', toolCallId,
  event: { type, data } as TraceStep['event'],
});

describe('a completed run that did nothing', () => {
  it('reads a refusal that opens the answer, and not one mentioned later', () => {
    expect(saysNotDone('Não registrei a conta a pagar de R$ 37,00.')).toBe(true);
    expect(saysNotDone('**Não criei** a campanha.')).toBe(true);
    expect(saysNotDone("I couldn't create it.")).toBe(true);
    expect(saysNotDone('Criei a campanha. Não publiquei nada ainda.')).toBe(false);
  });

  it('counts a rejected or denied action that never went through', () => {
    const rejected = [
      step(1, AgentRunEventType.ToolCallStarted, { toolName: 'create_bill' }),
      step(2, AgentRunEventType.ApprovalDecided, { decision: 'rejected' }),
    ];
    expect(isNotDone(rejected, 'Ok.')).toBe(true);
    expect(isNotDone([...rejected, step(3, AgentRunEventType.ToolCallCompleted, { toolName: 'create_bill' }, 'c2')], 'Pronto.')).toBe(false);
    expect(isNotDone([step(1, AgentRunEventType.ToolCallCompleted, { toolName: 'search', isError: true })], 'Aqui está.')).toBe(false);
  });
});

describe('the title of a listed run', () => {
  it('names the action a request names', () => {
    expect(actionTitle('Chame a ferramenta delete_memory com memoryId 666054f3')).toBeTruthy();
    expect(actionTitle('Crie um post')).toBeUndefined();
  });

  it('says which request a short reply answers', () => {
    const run = (runId: string, summary: string, createdAt: string, sessionId = 's1') => ({ runId, summary, createdAt, sessionId });
    const listed = [run('a', 'Crie a campanha', '2026-01-01T10:00:00Z'), run('b', 'sim', '2026-01-01T10:01:00Z'), run('c', 'Outra', '2026-01-01T10:00:30Z', 's2')];
    expect(answeredRequest(listed[1], listed)).toBe('Crie a campanha');
    expect(answeredRequest(listed[0], listed)).toBeUndefined();
  });
});
