import { describe, expect, it } from 'vitest';
import { describeAuditDetail } from './auditDetail';

describe('values of an audit detail', () => {
  it('names permissions and writes an instant as a date', () => {
    const view = describeAuditDetail(JSON.stringify({ permissions: ['lari.runs.execute', 'lari.tools.execute'], expiresAt: '2026-12-25T08:06:20.0496557+00:00' }));
    if (view.kind !== 'fields') throw new Error(view.kind);
    expect(view.fields[0].value).toBe('Run agents, Use tools');
    expect(view.fields[1].value).not.toContain('T08:06');
  });
});
