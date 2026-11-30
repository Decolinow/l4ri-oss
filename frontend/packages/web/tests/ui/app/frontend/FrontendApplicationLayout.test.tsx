import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { expect, test, vi } from 'vitest';
import { FrontendApplicationLayout } from '../../../../dist/app/frontend/FrontendApplicationLayout.js';

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({
    profile: { displayName: 'Test User', userName: 'testuser', email: 'test@example.com' },
    logout: vi.fn(),
  }),
}));

vi.mock('../../../../dist/design-system/theme/index.js', () => ({
  useLariTheme: () => ({ mode: 'light', toggleMode: vi.fn(), setMode: vi.fn() }),
}));

test('keeps core workspace routes outside the admin navigation shell', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="core" navigate={() => undefined}>
      <div>Chat content</div>
    </FrontendApplicationLayout>,
  );

  expect(screen.getByText('Chat content')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).toBeInTheDocument();
});

test('shows the navigation sidebar and signed-in user header for business module routes', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="reports" navigate={() => undefined}>
      <div>Module content</div>
    </FrontendApplicationLayout>,
  );

  expect(screen.getByText('Module content')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).toBeInTheDocument();
  expect(screen.getByText('Test User')).toBeInTheDocument();
});

test('renders a core route inside the shell when the route asks for the page layout', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="core" layout="page" navigate={() => undefined}>
      <div>Trace content</div>
    </FrontendApplicationLayout>,
  );

  expect(screen.getByText('Trace content')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__sidebar')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__header')).toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).not.toBeInTheDocument();
});

test('lets a module route opt into the workspace layout', () => {
  const { container } = render(
    <FrontendApplicationLayout moduleId="reports" layout="workspace" navigate={() => undefined}>
      <div>Canvas</div>
    </FrontendApplicationLayout>,
  );

  expect(container.querySelector('.frontend-app-shell__sidebar')).not.toBeInTheDocument();
  expect(container.querySelector('.frontend-app-shell__content--workspace')).toBeInTheDocument();
});

test('provides an accessible mobile navigation drawer trigger', () => {
  render(
    <FrontendApplicationLayout moduleId="reports" navigate={() => undefined}>
      <div>Module content</div>
    </FrontendApplicationLayout>,
  );

  fireEvent.click(screen.getByRole('button', { name: 'Open application navigation' }));
  expect(screen.getByRole('dialog', { name: 'Application navigation' })).toBeInTheDocument();
});
