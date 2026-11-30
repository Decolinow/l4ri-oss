import React from 'react';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { useLariConfirm } from '../../../../dist/design-system/hooks/useLariConfirm.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

function Harness() {
  const { confirm } = useLariConfirm();
  const [result, setResult] = React.useState('pending');
  return (
    <div>
      <div data-testid="result">{result}</div>
      <button type="button" onClick={async () => setResult((await confirm('Delete this?')) ? 'confirmed' : 'cancelled')}>
        trigger
      </button>
    </div>
  );
}

/**
 * Rendered within LariThemeProvider, matching production (see index.tsx):
 * confirm() resolves via antd's App context (App.useApp().modal.confirm).
 * Without an <App> ancestor it falls back to antd's static Modal.confirm,
 * which renders into a separate React root and has flaky event delegation
 * on rapid re-invocation under React 18/19 - confirmed while debugging
 * LariChat.test.tsx's double confirm-cycle test.
 */
describe('useLariConfirm', () => {
  it('resolves false when cancelled', async () => {
    render(<LariThemeProvider><Harness /></LariThemeProvider>);

    fireEvent.click(screen.getByText('trigger'));
    expect(await screen.findByText('Delete this?')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(screen.getByTestId('result')).toHaveTextContent('cancelled'));
  });

  it('resolves true when confirmed', async () => {
    render(<LariThemeProvider><Harness /></LariThemeProvider>);

    fireEvent.click(screen.getByText('trigger'));
    expect(await screen.findByText('Delete this?')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(screen.getByTestId('result')).toHaveTextContent('confirmed'));
  });

  it('supports a second confirm cycle after a cancel, with no wait in between', async () => {
    render(<LariThemeProvider><Harness /></LariThemeProvider>);

    fireEvent.click(screen.getByText('trigger'));
    expect(await screen.findByText('Delete this?')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));

    fireEvent.click(screen.getByText('trigger'));
    expect(await screen.findByText('Delete this?')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }));

    await waitFor(() => expect(screen.getByTestId('result')).toHaveTextContent('confirmed'));
  });

  it('supports a custom confirm label', async () => {
    function CustomHarness() {
      const { confirm } = useLariConfirm();
      return (
        <button type="button" onClick={() => confirm('Reset this?', { confirmLabel: 'Reset' })}>
          trigger
        </button>
      );
    }

    render(<LariThemeProvider><CustomHarness /></LariThemeProvider>);

    fireEvent.click(screen.getByText('trigger'));
    expect(await screen.findByRole('button', { name: 'Reset' })).toBeInTheDocument();
  });
});
