import React, { useState } from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { LariModal } from '../../../../dist/design-system/components/LariModal.js';
import { LariDrawer } from '../../../../dist/design-system/components/LariDrawer.js';

/** A page whose button opens the dialog and whose parent closes it by unmounting, the way every LariModal is used. */
function Opener({ children, drawer = false }: { children?: React.ReactNode; drawer?: boolean }) {
  const [open, setOpen] = useState(false);
  const close = () => setOpen(false);
  return (
    <>
      <button type="button" onClick={() => setOpen(true)}>New budget</button>
      <button type="button">Other control</button>
      {open && !drawer && <LariModal title="Budget" onClose={close}>{children}</LariModal>}
      {open && drawer && <LariDrawer title="Budget" onClose={close}>{children}</LariDrawer>}
    </>
  );
}

const tab = (shiftKey = false) => fireEvent.keyDown(document.activeElement as Element, { key: 'Tab', shiftKey });

describe('dialog focus', () => {
  it('Tab on the last control of a dialog goes to the first, and Shift+Tab on the first goes to the last', async () => {
    render(
      <Opener>
        <input aria-label="Name" />
        <button type="button">Cancel</button>
        <button type="button">Save</button>
      </Opener>
    );
    const opener = screen.getByRole('button', { name: 'New budget' });
    opener.focus();
    fireEvent.click(opener);
    await screen.findByRole('dialog', { name: 'Budget' });

    const name = screen.getByLabelText('Name');
    const save = screen.getByRole('button', { name: 'Save' });
    const close = screen.getByRole('button', { name: 'Close' });

    // The Close icon is the first control of the dialog and Save the last: the wrap covers both ends.
    save.focus();
    tab();
    expect(document.activeElement).toBe(close);

    tab(true);
    expect(document.activeElement).toBe(save);

    // The middle of the dialog is left to the browser: nothing is intercepted.
    name.focus();
    const middle = new KeyboardEvent('keydown', { key: 'Tab', bubbles: true, cancelable: true });
    name.dispatchEvent(middle);
    expect(middle.defaultPrevented).toBe(false);
  });

  it('gives the focus back to the control that opened the dialog when it closes with Escape', async () => {
    render(
      <Opener>
        <button type="button">Save</button>
      </Opener>
    );
    const opener = screen.getByRole('button', { name: 'New budget' });
    opener.focus();
    fireEvent.click(opener);
    await screen.findByRole('dialog', { name: 'Budget' });

    fireEvent.keyDown(screen.getByRole('dialog', { name: 'Budget' }), { key: 'Escape', code: 'Escape' });

    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Budget' })).not.toBeInTheDocument());
    expect(document.activeElement).toBe(opener);
  });

  it('gives the focus back when the dialog closes with its Close icon', async () => {
    render(
      <Opener>
        <button type="button">Save</button>
      </Opener>
    );
    const opener = screen.getByRole('button', { name: 'New budget' });
    opener.focus();
    fireEvent.click(opener);
    await screen.findByRole('dialog', { name: 'Budget' });

    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Budget' })).not.toBeInTheDocument());
    expect(document.activeElement).toBe(opener);
  });

  it('a drawer gives the focus back to its opener too', async () => {
    render(
      <Opener drawer>
        <button type="button">Save</button>
      </Opener>
    );
    const opener = screen.getByRole('button', { name: 'New budget' });
    opener.focus();
    fireEvent.click(opener);
    await screen.findByRole('dialog');

    fireEvent.click(screen.getByRole('button', { name: 'Close' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument());
    expect(document.activeElement).toBe(opener);
  });
});
