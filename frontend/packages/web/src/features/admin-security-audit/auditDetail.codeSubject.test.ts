import { describe, expect, it } from 'vitest';
import { auditActionSentence, describeAuditDetail } from './auditDetail';

const detail = JSON.stringify({
  actionLabel: 'Change request succeeded', actionSubject: 'DataAcquisition.SetSourcePolicy sourceId=receita',
  module: 'data-acquisition', action: 'DataAcquisition.SetSourcePolicy', method: 'PUT',
});

describe('a generic module mirror', () => {
  it('leaves the controller action to the raw detail', () => {
    expect(auditActionSentence(detail)).toBe('Change request succeeded');
    const view = describeAuditDetail(detail);
    expect(view.kind === 'fields' && view.fields.some((field) => field.value.includes('SetSourcePolicy'))).toBe(false);
    expect(view.kind === 'fields' && view.raw.includes('SetSourcePolicy')).toBe(true);
  });

  it('keeps a subject written for people', () => {
    expect(auditActionSentence('{"actionLabel":"Approved a source policy","actionSubject":"Serpro: test"}')).toBe('Approved a source policy: Serpro: test');
  });
});
