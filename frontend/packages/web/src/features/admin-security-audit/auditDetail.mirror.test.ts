import { describe, expect, it } from 'vitest';
import { auditActionSentence, describeAuditDetail } from './auditDetail';

const id = '01a2a436-0000-7000-8000-000000000000';

describe('a module mirror entry', () => {
  it('names the tool in words and leaves the record id out of the sentence', () => {
    const sentence = auditActionSentence(JSON.stringify({ actionLabel: 'Module action recorded', actionSubject: `financial_register_document ${id}` }));
    expect(sentence).not.toContain(id);
    expect(sentence).not.toContain('financial_register_document');
  });

  it('says a module event code in words, whatever shape its record id has', () => {
    const sentence = auditActionSentence(JSON.stringify({ actionLabel: 'Module action recorded', actionSubject: 'job_succeeded cmj_01a2a43600007000800000000000' }));
    expect(sentence).toContain('Media request finished');
    expect(sentence).not.toContain('cmj_');
  });

  it('does not print the id of a custom profile', () => {
    const view = describeAuditDetail(JSON.stringify({ profileIds: ['apf_0123456789abcdef0123456789abcdef'] }));
    expect(view.kind === 'fields' && view.fields[0].value).toBe('Custom profile');
  });
});
