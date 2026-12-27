import { describe, expect, it } from 'vitest';
import { withoutSupersededPolls } from '../../../../src/features/chat/AgentActionGroupView';
import type { ChatTimelineItem, ToolCall } from '../../../../src/types';

const call = (id: string, result: string): ToolCall => ({
  id, toolName: 'video_story_plan', arguments: '{}', sequence: 1, status: 'completed', result,
});

describe('polling steps', () => {
  it('lists one step for a call that was repeated while the portrait was drawn', () => {
    const calls = [call('a', '{"portraitPending":true}'), call('b', '{"portraitPending":true}'), call('c', '{"portraitPending":false}')];
    const items = calls.map((entry) => ({ id: entry.id, kind: 'tool', toolCallId: entry.id }) as unknown as ChatTimelineItem);
    expect(withoutSupersededPolls(items, calls).map((item) => item.id)).toEqual(['c']);
  });
});
