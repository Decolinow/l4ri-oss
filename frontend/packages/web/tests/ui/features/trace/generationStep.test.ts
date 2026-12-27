import { expect, test } from 'vitest';
import { projectEventToStep } from '../../../../dist/features/trace/traceProjection.js';
import { AgentRunEventType } from '../../../../dist/types/index.js';

test('a media generation is a named trace step that keeps the runtime line with its cost', () => {
  const step = projectEventToStep({
    type: AgentRunEventType.GenerationRecorded,
    message: "Tool 'paint' (call-1) generated image | Model: acme/pic | Est. Cost: 0.040000 USD",
    timestamp: '2026-01-01T00:00:00Z',
    eventId: 'e1',
    runId: 'r1',
    sequence: 1,
    tenantId: 't',
    data: { kind: 'image', provider: 'acme', modelId: 'pic', estimatedCost: 0.04, currency: 'USD' },
  } as never);

  expect(step.title).toBe('Media generated: image');
  expect(step.detail).toContain('0.040000 USD');
});
