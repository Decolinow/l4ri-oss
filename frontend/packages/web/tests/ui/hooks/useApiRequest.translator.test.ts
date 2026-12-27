import { renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useApiRequest } from '../../../dist/hooks/useApiRequest.js';
import { setErrorTextTranslator } from '../../../dist/services/http/apiError.js';

const apiFetch = vi.fn();
vi.mock('../../../dist/app/AuthContext.js', () => ({ useAuth: () => ({ apiFetch }) }));

describe('useApiRequest with a host translator', () => {
  afterEach(() => setErrorTextTranslator(undefined));

  it('translates the message, the detail and the field errors, not the code', async () => {
    setErrorTextTranslator((text, status) => `${status}:${text}`);
    apiFetch.mockResolvedValue(new Response(JSON.stringify({ message: 'No.', code: 'nope', errors: ['Bad.'] }), { status: 400 }));
    const { result } = renderHook(() => useApiRequest());

    await expect(result.current('/api/x')).rejects.toMatchObject({ message: '400:No.', detail: '400:No.', code: 'nope', fieldErrors: ['400:Bad.'] });
  });

  it('shows the reason a localizing server kept aside, when the host knows it', async () => {
    setErrorTextTranslator((text) => (text === 'Pick one.' ? 'Escolha um.' : text));
    const answer = (originalMessage: string) => new Response(JSON.stringify({ message: 'Geral.', originalMessage }), { status: 400 });
    const { result } = renderHook(() => useApiRequest());

    apiFetch.mockResolvedValue(answer('Pick one.'));
    await expect(result.current('/api/x')).rejects.toMatchObject({ message: 'Escolha um.', detail: 'Escolha um.' });
    apiFetch.mockResolvedValue(answer('Unknown.'));
    await expect(result.current('/api/x')).rejects.toMatchObject({ message: 'Geral.', detail: 'Geral.' });
  });
});
