import { describe, expect, test } from 'vitest';
import { auditSearchParams, describeAuditMatches } from '../../../../dist/features/admin-security-audit/auditFilter.js';

const base = { eventFilter: 'all', hideSignIns: true, query: '' };
const labels = [['LoginSucceeded', 'Login succeeded'], ['TenantSuspended', 'Organization suspended']] as const;

describe('auditSearchParams', () => {
  test('leaves successful sign-ins out unless a type is picked', () => {
    expect(auditSearchParams(base, labels).toString()).toBe('excludeSignIns=true');
    expect(auditSearchParams({ ...base, hideViews: true }, labels).get('excludeViews')).toBe('true');
    expect(auditSearchParams({ ...base, eventFilter: 'LoginSucceeded' }, labels).toString()).toBe('action=LoginSucceeded');
    expect(auditSearchParams({ ...base, hideSignIns: false }, labels).toString()).toBe('');
  });
  test('sends the exact address to filter by', () => {
    expect(auditSearchParams({ ...base, sourceIp: ' 203.0.113.7 ' }, labels).get('sourceIp')).toBe('203.0.113.7');
    expect(auditSearchParams({ ...base, sourceIp: '  ' }, labels).has('sourceIp')).toBe(false);
  });
  test('sends whole local days, the last one included', () => {
    const params = auditSearchParams({ ...base, from: new Date(2024, 0, 5, 15), to: new Date(2024, 0, 31, 8) }, labels);
    expect(params.get('from')).toBe(new Date(2024, 0, 5).toISOString());
    expect(params.get('before')).toBe(new Date(2024, 1, 1).toISOString());
  });
  test('sends the text and the actions whose shown name matches it', () => {
    const params = auditSearchParams({ ...base, query: '  suspen ' }, labels);
    expect(params.get('q')).toBe('suspen');
    expect(params.getAll('textAction')).toEqual(['TenantSuspended']);
  });
});

test('counts the matches only when the filters narrow and the server counted', () => {
  expect(describeAuditMatches(true, 1)).toBe('1 event matches the filters.');
  expect(describeAuditMatches(true, 7)).toBe('7 events match the filters.');
  expect(describeAuditMatches(false, 7)).toBeUndefined();
  expect(describeAuditMatches(true, undefined)).toBeUndefined();
});
