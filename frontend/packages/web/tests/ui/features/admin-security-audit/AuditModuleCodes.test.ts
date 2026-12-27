import { describe, expect, it } from 'vitest';
import { describeAuditDetail } from '../../../../dist/features/admin-security-audit/auditDetail.js';

describe('module call detail', () => {
  it('leaves a dotted action code and its permission to the raw payload', () => {
    const view = describeAuditDetail(JSON.stringify({ module: 'demo', action: 'channel.site.save', permission: 'acme.channels.manage' }));
    expect(view.kind === 'fields' && view.fields.map((field) => field.value)).toEqual(['demo']);
    expect(view.kind === 'fields' && view.raw).toContain('channel.site.save');
  });
});
