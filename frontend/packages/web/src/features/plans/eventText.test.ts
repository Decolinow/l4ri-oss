import { describe, expect, it } from 'vitest';
import { eventText, stopEvent, type PlanEvent } from './plansApi';

const event = (sequence: number, kind: string, summary: string) => ({ sequence, kind, summary, at: '2026-12-25T10:00:00Z' }) as unknown as PlanEvent;

describe('plan journal', () => {
  it('reads the server sentences for limits, pauses and redone tasks', () => {
    expect(eventText('Paused: Duration limit reached.')).toBe('Time limit reached');
    expect(eventText('Paused: NeedsInput.')).toBe('Needs a decision from you');
    expect(eventText('Task Draft is done again.')).toBe('');
  });

  it('gives the latest stop, a limit included, instead of an older pause', () => {
    const events = [event(1, 'Paused', 'The plan could not be changed; a person has to decide.'), event(2, 'LimitReached', 'Paused: Duration limit reached.')];
    expect(stopEvent('Paused', events)?.sequence).toBe(2);
    expect(stopEvent('Running', events)).toBeUndefined();
  });
});
