import { describe, expect, it } from 'vitest';
import { orderGroupItems } from '../../../../dist/features/chat/AgentActionGroupView.js';

const item = (id: string, kind: string, status?: string) => ({ id, kind, sequence: 0, status }) as never;

describe('orderGroupItems', () => {
  it('lists a finished lifecycle card last and keeps the other steps in order', () => {
    const ordered = orderGroupItems([
      item('activity', 'activity', 'completed'),
      item('thinking', 'thinking'),
      item('tool-1', 'tool'),
      item('tool-2', 'tool'),
    ]);
    expect(ordered.map((entry) => entry.id)).toEqual(['thinking', 'tool-1', 'tool-2', 'activity']);
  });

  it('leaves a running lifecycle card where it is', () => {
    const ordered = orderGroupItems([item('activity', 'activity', 'running'), item('tool-1', 'tool')]);
    expect(ordered.map((entry) => entry.id)).toEqual(['activity', 'tool-1']);
  });

  it('puts a stopped one last as well', () => {
    const ordered = orderGroupItems([item('activity', 'activity', 'failed'), item('tool-1', 'tool')]);
    expect(ordered.map((entry) => entry.id)).toEqual(['tool-1', 'activity']);
  });
});
