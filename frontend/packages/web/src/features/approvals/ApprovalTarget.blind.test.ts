import { describe, expect, it } from 'vitest';
import { approvalIsBlind } from './ApprovalTarget';

describe('a call that names nothing a person can read', () => {
  it('is blind when it carries only ids', () => {
    expect(approvalIsBlind({ arguments: '{"jobId":"8a1f","brandId":"b1"}' })).toBe(true);
    expect(approvalIsBlind({ argumentsSummary: 'jobId=8a1f' })).toBe(true);
  });

  it('is not blind with a preview or words of its own', () => {
    expect(approvalIsBlind({ arguments: '{"jobId":"8a1f"}', preview: { subject: 'Weekly video', lines: [], missing: false } })).toBe(false);
    expect(approvalIsBlind({ arguments: '{"campaignId":"c","prompt":"A cat"}' })).toBe(false);
  });

  it('is blind when the server could not show the preview', () => {
    expect(approvalIsBlind({ arguments: '{"title":"Launch"}', previewUnavailable: true })).toBe(true);
  });
});
