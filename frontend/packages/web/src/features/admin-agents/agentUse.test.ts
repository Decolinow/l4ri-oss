import { describe, expect, it } from 'vitest';
import type { AdminAgent } from '../../types';
import { describeAgentUse } from './agentUse';

const agent = (id: string, over: Partial<AdminAgent> = {}) =>
  ({ id, name: id, isEnabled: true, delegationTargetIds: [], disabledChannels: [], ...over }) as unknown as AdminAgent;

describe('how an agent is used', () => {
  it('warns about an agent nobody delegates to and no channel reaches', () => {
    const lonely = agent('lonely', { isDelegationOnly: true });

    expect(describeAgentUse(lonely, [lonely]).unused).toBe(true);
  });

  it('names who delegates to it', () => {
    const child = agent('child', { isDelegationOnly: true });
    const parent = agent('parent', { delegationTargetIds: ['child'] });

    expect(describeAgentUse(child, [parent, child])).toEqual({ sentences: ['Delegated by parent'], unused: false });
  });

  it('lists the channels it serves', () => {
    const open = agent('open', { disabledChannels: ['alexa', 'api'] });

    expect(describeAgentUse(open, [open]).sentences).toEqual(['Answers on Web, WhatsApp']);
  });
});
