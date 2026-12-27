import { beforeAll, describe, expect, it } from 'vitest';
import { setDefaultLanguage } from '../../../src/app/preferences/userPreferences';
import { registerMessages } from '../../../src/i18n';
import { describeAuditActor } from '../../../src/features/admin-security-audit/auditActor';
import { auditActionSentence, describeAuditDetail } from '../../../src/features/admin-security-audit/auditDetail';

beforeAll(() => {
  setDefaultLanguage('pt-BR');
  registerMessages('pt-BR', { 'Widgets listed': 'Listou os itens', 'Module action recorded': 'Ação de módulo registrada', 'System action': 'Ação do sistema', Removed: 'Removido' });
});

describe('module codes in the reader’s language', () => {
  it('translates a snake code the catalog knows', () => {
    expect(auditActionSentence(JSON.stringify({ actionLabel: 'Module action recorded', actionSubject: 'widgets_listed' }))).toBe('Listou os itens');
  });

  it('translates a result code and leaves an unknown one to the raw payload', () => {
    const known = describeAuditDetail(JSON.stringify({ actionLabel: 'Widgets listed', result: 'removed' }));
    const unknown = describeAuditDetail(JSON.stringify({ actionLabel: 'Widgets listed', result: 'add_thing' }));
    expect(known.kind === 'fields' && known.fields.map((field) => field.value)).toContain('Removido');
    expect(unknown.kind === 'fields' && unknown.fields.map((field) => field.value)).not.toContain('add_thing');
  });

  it('does not print the id a media computer signs with', () => {
    expect(describeAuditActor({ action: 'ModuleInvocationSucceeded', identifier: 'heavy-workers', userId: 'worker:wkr_01a275fc0dde71d4ac8f9e00e3d55b2a' }).text).not.toContain('wkr_');
  });
});
