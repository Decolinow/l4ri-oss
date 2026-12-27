import { describe, expect, it } from 'vitest';
import { guardrailBlockedMessage, guardrailChatText } from '../../src/utils/guardrailMessage';

describe('guardrailBlockedMessage', () => {
  it('names each reason once, in words', () => {
    const message = guardrailBlockedMessage(['secret.api_key', 'secret.token', 'injection.encoded'], 'en-US');
    expect(message).toContain('password or access key; it looks like an attempt');
    expect(message).not.toContain('secret.');
  });

  it('speaks Portuguese for a Portuguese locale and needs no reason', () => {
    expect(guardrailBlockedMessage(['pii.cpf'], 'pt-BR')).toContain('dados pessoais');
    expect(guardrailBlockedMessage(undefined, 'pt-BR')).toBe(
      'Sua mensagem não foi enviada: uma verificação de segurança a barrou. Mude a mensagem e envie de novo.',
    );
  });
});

describe('guardrailChatText', () => {
  it('translates the notice of a withheld answer and the checking status, and leaves other text alone', () => {
    const notice = 'This answer was withheld by a guardrail (deny.term).';
    expect(guardrailChatText(notice, 'pt-BR')).toBe('Esta resposta foi retida por uma verificação de segurança (usa um termo bloqueado).');
    expect(guardrailChatText(notice, 'en-US')).toBe('This answer was withheld by a safety check (it uses a blocked term).');
    expect(guardrailChatText('Checking the answer before showing it.', 'pt-BR')).toBe('Verificando a resposta antes de mostrar.');
    expect(guardrailChatText('All good.', 'pt-BR')).toBe('All good.');
  });
});
