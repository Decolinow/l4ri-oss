import { describe, expect, test } from 'vitest';
import { filterSessions, groupSessionsByDay } from '../../../../dist/features/chat/sessionList.js';

const now = new Date(2026, 11, 21, 15, 0);
const at = (daysAgo: number, id: string, extra: Record<string, unknown> = {}) => ({
  id, title: id, createdAt: new Date(2026, 11, 21 - daysAgo, 9, 0).toISOString(), ...extra,
});

describe('groupSessionsByDay', () => {
  test('groups by day in list order', () => {
    const groups = groupSessionsByDay([at(0, 'a'), at(0, 'b'), at(1, 'c'), at(3, 'd'), at(30, 'e')] as never, now);
    expect(groups.map((group) => [group.label, group.sessions.map((s) => s.id)])).toEqual([
      ['Today', ['a', 'b']], ['Yesterday', ['c']], ['Earlier this week', ['d']], ['November 2026', ['e']],
    ]);
  });
  test('pinned conversations form their own group before the days', () => {
    const groups = groupSessionsByDay([at(30, 'p', { pinnedAt: '2026-12-01T00:00:00Z' }), at(0, 'a')] as never, now);
    expect(groups.map((group) => [group.label, group.sessions.map((s) => s.id)])).toEqual([['Pinned', ['p']], ['Today', ['a']]]);
  });
  test('a conversation with no readable date lands in Earlier', () => {
    expect(groupSessionsByDay([{ id: 'x', title: 'x', createdAt: 'nope' }] as never, now)[0].label).toBe('Earlier');
  });
});

describe('filterSessions', () => {
  const list = [at(0, 'Refund policy', { agentName: 'Support Bot' }), at(0, 'Budget', { agentName: 'Finance' })] as never[];
  test('matches the title or the agent, ignoring case', () => {
    expect(filterSessions(list, ' refund ').map((s: any) => s.id)).toEqual(['Refund policy']);
    expect(filterSessions(list, 'FINANCE').map((s: any) => s.id)).toEqual(['Budget']);
    expect(filterSessions(list, '')).toHaveLength(2);
  });
});
