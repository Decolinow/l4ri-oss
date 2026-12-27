import { describe, expect, it } from 'vitest';
import { waitsForPerson } from './planAttention';
import { readPlan } from '../../features/plans/plansApi';

describe('plans that wait for the person', () => {
  it('counts an approval, a decision and a waiting task, not a running or finished plan', () => {
    expect(waitsForPerson(readPlan({ id: 'a', status: 'AwaitingApproval' }))).toBe(true);
    expect(waitsForPerson(readPlan({ id: 'b', status: 'Paused', pausedReason: 'NeedsInput' }))).toBe(true);
    expect(waitsForPerson(readPlan({ id: 'c', status: 'Running', attentionTasks: ['Check'] }))).toBe(true);
    expect(waitsForPerson(readPlan({ id: 'd', status: 'Running' }))).toBe(false);
    expect(waitsForPerson(readPlan({ id: 'e', status: 'Completed', attentionTasks: ['Check'] }))).toBe(false);
  });
});
