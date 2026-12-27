import { describe, expect, it } from 'vitest';
import { auditActionSentence, describeAuditDetail } from '../../../../src/features/admin-security-audit/auditDetail';
import { describeAuditActor } from '../../../../src/features/admin-security-audit/auditActor';
import { isInternalAddress } from '../../../../src/features/admin-security-audit/SecurityAuditAdminPanel';

const mirror = (actionLabel: string, actionSubject: string) => JSON.stringify({ actionLabel, actionSubject });

describe('a readable audit row', () => {
  it('names the module as the system when nobody is recorded, and never a star', () => {
    const entry = { action: 'ModuleInvocationSucceeded' as const, userId: null };
    expect(describeAuditActor({ ...entry, identifier: 'financial' }).text).toBe('System (Finance)');
    expect(describeAuditActor({ ...entry, identifier: 'brands', userId: 'system' }).text).toBe('System (Brand)');
    expect(describeAuditActor({ action: 'MemoriesBrowsed', identifier: '*', userId: null }).text).toBe('System');
  });

  it('names the person who caused a module event, not the module', () => {
    const actor = describeAuditActor(
      { action: 'ModuleInvocationSucceeded', identifier: 'crm', userId: 'u1' }, [{ userId: 'u1', displayName: 'Ana', email: '' }]);
    expect(actor).toMatchObject({ text: 'Ana', tooltip: undefined });
  });

  it('leaves a generic module sentence out and keeps the original in the raw payload', () => {
    const detail = mirror('Module action recorded', 'language_records_listed 0198-id');
    expect(auditActionSentence(mirror('Module action failed', 'language_records_listed'))).toBe('Failed: Language records listed');
    expect(auditActionSentence(detail)).not.toContain('Module action recorded');
    const view = describeAuditDetail(detail);
    expect(view.kind === 'fields' && view.raw).toContain('Module action recorded');
  });

  it('shows no address of the cluster or of a private network', () => {
    expect(['10.42.0.1', '::ffff:10.0.0.1', '172.20.1.1', '192.168.0.4', '127.0.0.1', '::1'].every(isInternalAddress)).toBe(true);
    expect(['203.0.113.7', '172.32.0.1', '2001:db8::1'].some(isInternalAddress)).toBe(false);
  });
});
