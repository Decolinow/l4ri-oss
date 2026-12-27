import { describe, expect, it } from 'vitest';
import { describeAuditActor } from '../../../dist/features/admin-security-audit/auditActor.js';
import { noRecordOfWho } from '../../../dist/utils/userLabels.js';

const ID = '01a22e78-6d38-7941-a370-9ab8d90a2c03';
const entry = { action: 'UserDeleted' as const, identifier: '', userId: ID };

describe('who did it', () => {
  it('uses the recorded name when the list cannot name the person', () => {
    expect(describeAuditActor({ ...entry, actorName: 'Ana', timestamp: '2027-01-02T10:00:00Z' }, null).text).toBe('Ana');
  });

  it('prefers the name in the list over the recorded one', () => {
    expect(describeAuditActor({ ...entry, actorName: 'Ana' }, [{ userId: ID, displayName: 'Ana Lima' }]).text).toBe('Ana Lima');
  });

  it('says there is no record, with the date only for an old event', () => {
    expect(describeAuditActor({ ...entry, timestamp: '2026-01-01T10:00:00Z' }, []).text).toMatch(/^No record of who it was \(before /);
    expect(noRecordOfWho('2027-01-02T10:00:00Z')).toBe('No record of who it was');
  });
});
