import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import {
  coreFrontendModules,
  LariApplication,
  type LariFrontendModule,
} from '../../../dist/app/index.js';

afterEach(() => {
  vi.restoreAllMocks();
  sessionStorage.clear();
});

test('shows module registration errors before starting the application', () => {
  const fetchSpy = vi.spyOn(globalThis, 'fetch');
  const invalidModule: LariFrontendModule = {
    id: 'broken-module',
    version: '1.0.0',
    label: 'Broken module',
    navigation: [],
    routes: [
      {
        id: 'broken-route',
        path: 'relative-path',
        screen: () => null,
      },
    ],
  };

  render(
    <LariApplication modules={[...coreFrontendModules, invalidModule]} />
  );

  expect(screen.getByRole('alert')).toBeInTheDocument();
  expect(screen.getByText('Frontend module registration failed')).toBeInTheDocument();
  expect(screen.getByText(/broken-module/)).toBeInTheDocument();
  expect(screen.getByText(/must use an absolute path/)).toBeInTheDocument();
  expect(fetchSpy).not.toHaveBeenCalled();
});

test('renders the initial administrator registration experience', async () => {
  vi.spyOn(globalThis, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({ requiresBootstrap: true }),
  } as Response);

  render(<LariApplication modules={coreFrontendModules} />);
  expect(await screen.findByRole('img', { name: /lari/i })).toBeInTheDocument();
  expect(await screen.findByText(/create the administrator/i)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: /create administrator account/i })).toBeInTheDocument();
});

test('offers enabled local and social registration methods', async () => {
  vi.spyOn(globalThis, 'fetch').mockResolvedValue({
    ok: true,
    json: async () => ({
      requiresBootstrap: false,
      registrationEnabled: true,
      passwordRegistrationEnabled: true,
      googleAuthenticationEnabled: true,
      gitHubAuthenticationEnabled: true,
      googleConfigured: true,
      gitHubConfigured: true,
    }),
  } as Response);

  render(<LariApplication modules={coreFrontendModules} />);

  expect(await screen.findByRole('button', { name: /google/i })).toBeInTheDocument();
  expect(screen.getByRole('button', { name: /github/i })).toBeInTheDocument();

  fireEvent.click(
    screen.getByRole('button', { name: /create an account/i })
  );

  expect(await screen.findByText(/create your account/i)).toBeInTheDocument();
  expect(
    screen.getByRole('button', { name: /create my account/i })
  ).toBeInTheDocument();
});
