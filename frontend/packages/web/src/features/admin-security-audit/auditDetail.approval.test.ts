import { describe, expect, it } from 'vitest';
import { plainAuditSentence } from './auditDetail';

describe('a tool approval in the audit', () => {
  it('leaves out the ids and keeps the reason as written', () => {
    const text = `Run ${'a'.repeat(32)}: tool call toolu_1 approved. Tool: financial_register_document Risk: Write. Reason: Checked the invoice.`;
    const shown = plainAuditSentence(text);
    expect(shown).toMatch(/^Tool call approved\. Tool: /);
    expect(shown).not.toContain('toolu_1');
    expect(shown.endsWith('Reason: Checked the invoice.')).toBe(true);
  });
});
