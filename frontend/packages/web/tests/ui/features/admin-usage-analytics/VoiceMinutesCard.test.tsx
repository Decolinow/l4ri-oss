import React from 'react';
import { render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AuthProvider } from '../../../../dist/app/AuthContext.js';
import { VoiceMinutesCard } from '../../../../dist/features/admin-usage-analytics/VoiceMinutesCard.js';
import { updatePreferences } from '../../../../dist/app/preferences/userPreferences.js';
import { ensureLanguage } from '../../../../dist/i18n/index.js';

describe('VoiceMinutesCard', () => {
  const originalFetch = global.fetch;

  afterEach(() => {
    global.fetch = originalFetch;
    sessionStorage.clear();
    updatePreferences({ language: 'en-US' });
  });

  it('says in Portuguese that the day restarts at midnight in Brasília', async () => {
    global.fetch = vi.fn(async () => ({
      ok: true,
      status: 200,
      headers: new Headers(),
      json: async () => ({ usageToday: { seconds: 120, people: 1 } }),
    }) as Response) as typeof fetch;
    updatePreferences({ language: 'pt-BR' });
    await ensureLanguage('pt-BR');
    render(<AuthProvider><VoiceMinutesCard /></AuthProvider>);
    expect(await screen.findByText(
      'Minutos: 2. Pessoas: 1. A contagem recomeça à meia-noite (horário de Brasília).',
    )).toBeInTheDocument();
    expect(screen.queryByText(/UTC/)).not.toBeInTheDocument();
  });
});
