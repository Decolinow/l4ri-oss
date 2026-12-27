import React from 'react';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, expect, test, vi } from 'vitest';
import { NotFoundScreen } from '../../../dist/app/NotFoundScreen.js';

vi.mock('../../../dist/app/frontend/frontendHostContext.js', () => ({ useFrontendHost: () => ({}) }));
const request = vi.fn(async () => ({ administrators: ['Ana Lima'], permissions: [] }));
vi.mock('../../../dist/hooks/useApiRequest.js', () => ({ useApiRequest: () => request }));

afterEach(cleanup);

test('a switched-off module says which it is, what it does and where to turn it on', () => {
  const navigate = vi.fn();
  render(<NotFoundScreen path="/sales" navigate={navigate} disabledModule="Sales" disabledModuleDescription="Follows your deals." modulesPath="/admin?tab=status&view=modules" />);

  expect(screen.getByRole('heading', { level: 1, name: 'Sales' })).toBeInTheDocument();
  expect(screen.getByText(/Follows your deals\./)).toBeInTheDocument();
  expect(screen.getByText('Sales is not turned on for this workspace.')).toBeInTheDocument();
  fireEvent.click(screen.getByRole('button', { name: 'Turn on in Modules' }));
  expect(navigate).toHaveBeenCalledWith('/admin?tab=status&view=modules');
});

test('without the right to switch modules on it names who to ask', async () => {
  render(<NotFoundScreen path="/sales" navigate={vi.fn()} disabledModule="Sales" />);

  expect(await screen.findByText(/to turn it on: Ana Lima\./)).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Turn on in Modules' })).not.toBeInTheDocument();
});

test('a page of the installation operator does not send anyone to an administrator', () => {
  render(<NotFoundScreen path="/tenants" navigate={vi.fn()} restrictedPage="Organizations" missingPermissions={['lari.tenants.manage']} />);

  expect(screen.getByRole('heading', { level: 1, name: 'Organizations' })).toBeInTheDocument();
  expect(screen.getByText('Only the operator of this installation opens this page.')).toBeInTheDocument();
});
