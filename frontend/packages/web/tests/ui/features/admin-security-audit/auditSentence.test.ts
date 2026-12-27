import { describe, expect, it } from 'vitest';
import { auditActionSentence, plainAuditSentence } from '../../../../src/features/admin-security-audit/auditDetail';

describe('audit sentences in words', () => {
  it('leaves out run and call ids and names the tool', () => {
    expect(plainAuditSentence('Run 0193a1b2c3d4e5f60718293a4b5c6d7e: tool call toolu_01Fw4gAbCdEfGhIj approved. Tool: studio_create_production Risk: Write.'))
      .toBe('Tool call approved. Tool: Studio create production. Risk: writes data.');
    expect(plainAuditSentence('Background action 0193a1b2-c3d4-e5f6-0718-293a4b5c6d7e: tool studio_create_production requested by agent Producer in run 0193a1b2c3d4e5f60718293a4b5c6d7e; waiting for approval.'))
      .toBe('Background action: Studio create production requested by agent Producer; waiting for approval.');
  });

  it('keeps other sentences as they are', () => {
    expect(plainAuditSentence('Changed the model of the agent.')).toBe('Changed the model of the agent.');
  });
});

it("a module's sentence replaces the generic event name", () => {
  expect(auditActionSentence('{"actionLabel":"Approved a site article","actionSubject":"Spring sale"}')).toBe('Approved a site article: Spring sale');
  expect(auditActionSentence('{"module":"dcs","action":"publish"}')).toBeUndefined();
  expect(auditActionSentence('Outcome=Succeeded')).toBeUndefined();
});
