import { describe, expect, it } from 'vitest';
import { describeToolArguments } from './approvalSummary';

describe('describeToolArguments for CRM and home calls', () => {
  it('reads a home action in words only when the call names a device', () => {
    expect(describeToolArguments('{"entityId":"cover.gate","service":"open_cover"}').rows.map((row) => row.value))
      .toContain('Open cover');
    expect(describeToolArguments('{"action":"open_cover"}').rows[0].value).toBe('open_cover');
  });

  it('labels the grouped CRM card', () => {
    expect(describeToolArguments('{"personName":"Ana","meetingDurationMinutes":30}').rows.map((row) => row.label))
      .toEqual(['Person name', 'Meeting duration minutes']);
  });
});
