import { describe, expect, it } from 'vitest';
import { describeAuditActor } from '../../../../dist/features/admin-security-audit/auditActor.js';
import { describeAuditDetail } from '../../../../dist/features/admin-security-audit/auditDetail.js';

const fields = (detail: object) => {
  const view = describeAuditDetail(JSON.stringify(detail));
  return view.kind === 'fields' ? view.fields : [];
};

describe('a readable audit event', () => {
  it('never takes a seeded access profile for the person who acted', () => {
    const entry = { action: 'AccessProfileCreated', identifier: 'apf_wwaypg7gvoh43zpkgutjcnsgga', userId: 'system' } as never;
    expect(describeAuditActor(entry).text).toBe('System');
  });

  it('leaves the technical action name to the raw payload when there is a sentence', () => {
    const values = fields({ actionLabel: 'Made a payment', module: 'financial', action: 'PaymentExecuted' }).map((field) => field.value);
    expect(values).not.toContain('PaymentExecuted');
    expect(values).toContain('financial');
  });

  it('keeps the action of an event without a sentence', () => {
    expect(fields({ action: 'demo_tool' }).map((field) => field.value)).toContain('demo_tool');
  });
});
