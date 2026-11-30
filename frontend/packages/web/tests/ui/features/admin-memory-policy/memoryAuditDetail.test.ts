import { describe, expect, it } from 'vitest';
import { describeMemoryAuditDetail } from '../../../../dist/features/admin-memory-policy/memoryAuditDetail.js';

describe('describeMemoryAuditDetail', () => {
  it('replaces the erased placeholders with one clear sentence and never doubles the deleted marker', () => {
    expect(describeMemoryAuditDetail({ detail: '[deleted]', deletedAt: '2026-01-03T00:00:00Z' })).toBe('Memory deleted; its text was erased');
    expect(describeMemoryAuditDetail({ detail: '[deleted]' })).toBe('Memory deleted; its text was erased');
    expect(describeMemoryAuditDetail({ detail: '[redacted]' })).toBe('Search text erased');
    expect(describeMemoryAuditDetail({ detail: '[deleted]', deletedAt: 'x' })).not.toMatch(/\(deleted\)/);
  });

  it('keeps a readable detail and marks it once when its memory is gone', () => {
    expect(describeMemoryAuditDetail({ detail: 'Saved a preference.' })).toBe('Saved a preference.');
    expect(describeMemoryAuditDetail({ detail: 'Saved a preference.', deletedAt: 'x' })).toBe('Saved a preference. (memory deleted)');
    expect(describeMemoryAuditDetail({ detail: '', deletedAt: 'x' })).toBe('Memory deleted; its text was erased');
  });
});
