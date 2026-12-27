import { describe, expect, it } from 'vitest';
import { ptBrAdminAccess } from '../../i18n/pt-BR/adminAccess';

describe('server sentences with a Portuguese text', () => {
  it.each([
    'Invalid email, password, or tenant.',
    'Invalid credentials.',
    'A password reset token was issued.',
    'Conversations',
    'Memories',
    'Agent tools',
  ])('translates %s', (sentence) => {
    expect((ptBrAdminAccess as Record<string, unknown>)[sentence]).toBeTruthy();
  });
});
