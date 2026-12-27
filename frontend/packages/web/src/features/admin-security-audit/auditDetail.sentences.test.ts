import { describe, expect, it } from 'vitest';
import { describeAuditActor } from './auditActor';
import { plainAuditSentence } from './auditDetail';

describe('audit sentences without ids or technical names', () => {
  it('says a background action in words', () => {
    expect(plainAuditSentence('Background action 0123456789abcdef0123456789abcdef: tool send_mail approved.'))
      .toBe('Background action approved. Tool: Send mail.');
  });

  it('names a part of the product that acted', () => {
    expect(describeAuditActor({ action: 'ModuleInvocationSucceeded', identifier: null, userId: 'agent-tools' }).text).toBe('System (Agent tools)');
  });
});

describe('sentences stored in technical words', () => {
  it('reads the second step of a sign-in as a person says it', () => {
    expect(plainAuditSentence('MFA challenge verified.')).toBe('Second-step code accepted.');
  });
});
