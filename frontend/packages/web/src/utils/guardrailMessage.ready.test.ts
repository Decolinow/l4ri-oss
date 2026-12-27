import { describe, expect, it } from 'vitest';
import { registerMessages, setDefaultLanguage } from '../i18n';
import { guardrailChatText } from './guardrailMessage';

describe('a ready notice in the chat', () => {
  it('reads in the person language when the product registered it', () => {
    const notice = 'Your voiceover is ready. It is waiting for review in the library.';
    registerMessages('pt-BR', { [notice]: 'Sua narração está pronta.' });
    setDefaultLanguage('pt-BR');
    expect(guardrailChatText(`${notice} More.`, 'pt-BR')).toBe('Sua narração está pronta. More.');
    setDefaultLanguage('en');
    expect(guardrailChatText(notice, 'en')).toBe(notice);
  });
});
