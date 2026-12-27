import { describe, expect, it } from 'vitest';
import type { ToolCall } from '../../types';
import { homeGaveNothing } from './HomeAccessHint';

const call = (toolName: string, result: string) => ({ id: '1', toolName, result }) as unknown as ToolCall;

describe('when the chat points at the home settings', () => {
  it('does when the home gave the person no device', () => {
    expect(homeGaveNothing(call('home.list_entities', '{"total":0,"entities":[]}'))).toBe(true);
    expect(homeGaveNothing(call('home.act_low', '{"error":"home_not_granted"}'))).toBe(true);
  });

  it('does not for a home with devices or for another tool', () => {
    expect(homeGaveNothing(call('home.list_entities', '{"total":10}'))).toBe(false);
    expect(homeGaveNothing(call('search_memory', '{"total":0}'))).toBe(false);
  });
});
