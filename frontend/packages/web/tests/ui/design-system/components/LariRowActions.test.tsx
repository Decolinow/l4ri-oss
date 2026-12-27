import { describe, expect, test, vi } from 'vitest';
import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import axe from 'axe-core';
import { LariRowActions } from '../../../../dist/design-system/components/LariRowActions.js';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';
import { clickRowAction } from '../../rowActionHelper';

const wrap = (node: React.ReactNode) => render(<LariThemeProvider>{node}</LariThemeProvider>);
const noop = () => undefined;

describe('LariRowActions', () => {
  test('renders icon buttons named "<Action> <row label>"', () => {
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'edit', label: 'Edit', onClick: noop },
          { key: 'delete', label: 'Delete', danger: true, onClick: noop },
        ]}
      />
    );
    expect(screen.getByRole('button', { name: 'Edit Alpha' })).toBeInTheDocument();
    // A destructive action is never inline: it lives in the menu.
    expect(screen.queryByRole('button', { name: 'Delete Alpha' })).toBeNull();
    expect(screen.getByRole('button', { name: 'More actions for Alpha' })).toBeInTheDocument();
    expect(screen.getByTitle('Edit Alpha')).toBe(screen.getByRole('button', { name: 'Edit Alpha' }));
  });

  test('falls back to the plain action name without a row label', () => {
    wrap(<LariRowActions actions={[{ key: 'edit', label: 'Edit', onClick: noop }]} />);
    expect(screen.getByRole('button', { name: 'Edit' })).toBeInTheDocument();
  });

  test('keyboard: an action is a focusable native button', () => {
    const onClick = vi.fn();
    wrap(<LariRowActions rowLabel="Alpha" actions={[{ key: 'edit', label: 'Edit', onClick }]} />);
    const button = screen.getByRole('button', { name: 'Edit Alpha' });
    expect(button.tagName).toBe('BUTTON');
    expect(button).not.toHaveAttribute('tabindex', '-1');
    button.focus();
    expect(button).toHaveFocus();
    fireEvent.click(button);
    expect(onClick).toHaveBeenCalledTimes(1);
  });

  test('a click does not bubble to the row', () => {
    const rowClick = vi.fn();
    const onClick = vi.fn();
    wrap(
      <div onClick={rowClick}>
        <LariRowActions rowLabel="Alpha" actions={[{ key: 'edit', label: 'Edit', onClick }]} />
      </div>
    );
    fireEvent.click(screen.getByRole('button', { name: 'Edit Alpha' }));
    expect(onClick).toHaveBeenCalledTimes(1);
    expect(rowClick).not.toHaveBeenCalled();
  });

  test('never shows a destructive action inline: it is last in the menu, after a divider', async () => {
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'delete', label: 'Delete', danger: true, onClick: noop },
          { key: 'edit', label: 'Edit', onClick: noop },
        ]}
      />
    );
    const names = screen.getAllByRole('button').map((button) => button.getAttribute('aria-label'));
    expect(names).toEqual(['Edit Alpha', 'More actions for Alpha']);
    fireEvent.click(screen.getByRole('button', { name: 'More actions for Alpha' }));
    const items = await screen.findAllByRole('menuitem');
    expect(items.map((item) => item.textContent)).toEqual(['Delete']);
    expect(document.querySelector('.ant-dropdown-menu-item-danger')?.textContent).toBe('Delete');
  });

  test('keepInline keeps one half of a decision (Deny) inline and showLabel prints the label', () => {
    wrap(
      <LariRowActions
        rowLabel="Call"
        max={3}
        actions={[
          { key: 'approve', label: 'Approve', icon: <span />, primary: true, showLabel: true, onClick: noop },
          { key: 'deny', label: 'Deny', icon: <span />, danger: true, keepInline: true, showLabel: true, onClick: noop },
          { key: 'trace', label: 'Open trace', onClick: noop },
        ]}
      />
    );
    expect(screen.getByRole('button', { name: 'Approve Call' })).toHaveTextContent('Approve');
    expect(screen.getByRole('button', { name: 'Deny Call' })).toHaveTextContent('Deny');
    expect(screen.getByRole('button', { name: 'Deny Call' })).toHaveClass('ant-btn-dangerous');
  });

  test('moves extra actions into a "More actions" overflow menu with danger last', async () => {
    const onArchive = vi.fn();
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'edit', label: 'Edit', primary: true, onClick: noop },
          { key: 'archive', label: 'Archive', onClick: onArchive },
          { key: 'delete', label: 'Delete', danger: true, onClick: noop },
        ]}
      />
    );
    expect(screen.getByRole('button', { name: 'Edit Alpha' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Archive Alpha' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Delete Alpha' })).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: 'More actions for Alpha' }));
    const items = await screen.findAllByRole('menuitem');
    expect(items.map((item) => item.textContent)).toEqual(['Archive', 'Delete']);
    expect(document.querySelector('.ant-dropdown-menu-item-divider')).not.toBeNull();
    expect(document.querySelector('.ant-dropdown-menu-item-danger')?.textContent).toBe('Delete');

    fireEvent.click(items[0]);
    expect(onArchive).toHaveBeenCalledTimes(1);
  });

  test('the primary action stays inline even when it is not first', () => {
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'a', label: 'Archive', onClick: noop },
          { key: 'b', label: 'Edit', primary: true, onClick: noop },
          { key: 'c', label: 'Delete', danger: true, onClick: noop },
        ]}
      />
    );
    expect(screen.getByRole('button', { name: 'Edit Alpha' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Archive Alpha' })).toBeNull();
  });

  test('max controls how many actions stay inline', () => {
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        max={3}
        actions={[
          { key: 'a', label: 'Edit', onClick: noop },
          { key: 'b', label: 'Archive', onClick: noop },
          { key: 'c', label: 'Delete', danger: true, onClick: noop },
        ]}
      />
    );
    // Edit and Archive stay inline; Delete is in the menu, which is the third control.
    expect(screen.getAllByRole('button')).toHaveLength(3);
    expect(screen.getByRole('button', { name: 'More actions for Alpha' })).toBeInTheDocument();
  });

  test('a confirm action asks first, names the item, and runs only when confirmed', async () => {
    const onClick = vi.fn();
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          {
            key: 'delete',
            label: 'Delete',
            danger: true,
            onClick,
            confirm: { title: 'Delete Alpha?', description: 'Alpha will be removed permanently.', okText: 'Delete Alpha' },
          },
        ]}
      />
    );
    await clickRowAction('Delete', 'Alpha');
    expect(await screen.findByText('Alpha will be removed permanently.')).toBeInTheDocument();
    expect(document.querySelector('.ant-modal-confirm-title')?.textContent).toBe('Delete Alpha?');
    expect(onClick).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByText('Alpha will be removed permanently.')).toBeNull());
    expect(onClick).not.toHaveBeenCalled();

    await clickRowAction('Delete', 'Alpha');
    await screen.findByText('Alpha will be removed permanently.');
    const ok = document.querySelector('.ant-modal-confirm-btns .ant-btn-dangerous') as HTMLElement;
    expect(ok.textContent).toBe('Delete Alpha');
    fireEvent.click(ok);
    await waitFor(() => expect(onClick).toHaveBeenCalledTimes(1));
  });

  test('a confirm action in the overflow menu also asks first', async () => {
    const onClick = vi.fn();
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'edit', label: 'Edit', primary: true, onClick: noop },
          { key: 'archive', label: 'Archive', onClick: noop },
          { key: 'delete', label: 'Delete', danger: true, onClick, confirm: { title: 'Delete Alpha?', description: 'Cannot be undone.', okText: 'Delete' } },
        ]}
      />
    );
    fireEvent.click(screen.getByRole('button', { name: 'More actions for Alpha' }));
    fireEvent.click((await screen.findAllByRole('menuitem'))[1]);
    expect(await screen.findByText('Cannot be undone.')).toBeInTheDocument();
    expect(onClick).not.toHaveBeenCalled();
  });

  test('a disabled action does not run and explains why', async () => {
    const onClick = vi.fn();
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[{ key: 'edit', label: 'Edit', disabled: true, disabledReason: 'Built-in skills cannot be edited', onClick }]}
      />
    );
    const button = screen.getByRole('button', { name: 'Edit Alpha' });
    expect(button).toHaveAttribute('aria-disabled', 'true');
    expect(button).toHaveAccessibleDescription('Built-in skills cannot be edited');
    fireEvent.click(button);
    expect(onClick).not.toHaveBeenCalled();
    fireEvent.mouseEnter(button);
    expect(await screen.findByRole('tooltip')).toHaveTextContent('Built-in skills cannot be edited');
  });

  test('a disabled action in the overflow menu is inert', async () => {
    const onClick = vi.fn();
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'edit', label: 'Edit', primary: true, onClick: noop },
          { key: 'archive', label: 'Archive', disabled: true, disabledReason: 'Already archived', onClick },
          { key: 'delete', label: 'Delete', danger: true, onClick: noop },
        ]}
      />
    );
    fireEvent.click(screen.getByRole('button', { name: 'More actions for Alpha' }));
    const item = (await screen.findAllByRole('menuitem'))[0];
    expect(item).toHaveAttribute('aria-disabled', 'true');
    fireEvent.click(item);
    expect(onClick).not.toHaveBeenCalled();
  });

  test('renders nothing when there are no actions', () => {
    const { container } = wrap(<LariRowActions rowLabel="Alpha" actions={[]} />);
    expect(container.querySelector('.lari-row-actions')).toBeNull();
  });

  test('has no axe violations with inline, disabled and overflow actions', async () => {
    const { container } = wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'edit', label: 'Edit', primary: true, disabled: true, disabledReason: 'Locked', onClick: noop },
          { key: 'archive', label: 'Archive', onClick: noop },
          { key: 'delete', label: 'Delete', danger: true, onClick: noop },
        ]}
      />
    );
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations.map((violation) => violation.id)).toEqual([]);
  });
});

describe('LariRowActions primary action variant', () => {
  test('the primary action of an item that needs a decision is a filled button named with the item title', () => {
    wrap(
      <LariRowActions
        rowLabel="Send invoice"
        actions={[
          { key: 'open', label: 'Open', primary: true, needsDecision: true, onClick: noop },
          { key: 'trace', label: 'View trace', onClick: noop },
        ]}
      />
    );
    const open = screen.getByRole('button', { name: 'Open Send invoice' });
    expect(open).toHaveClass('ant-btn-primary');
    expect(open).toHaveClass('lari-row-actions__button--filled');
    expect(screen.getByRole('button', { name: 'View trace Send invoice' })).not.toHaveClass('ant-btn-primary');
  });

  test('an informational row keeps the link style', () => {
    wrap(<LariRowActions rowLabel="Send invoice" actions={[{ key: 'open', label: 'Open', primary: true, onClick: noop }]} />);
    const open = screen.getByRole('button', { name: 'Open Send invoice' });
    expect(open).toHaveClass('ant-btn-link');
    expect(open).not.toHaveClass('ant-btn-primary');
  });

  test('only the primary action is filled, and a host can override with variant', () => {
    wrap(
      <LariRowActions
        rowLabel="Alpha"
        actions={[
          { key: 'a', label: 'Review', primary: true, needsDecision: true, variant: 'link', onClick: noop },
          { key: 'b', label: 'Details', needsDecision: true, onClick: noop },
        ]}
      />
    );
    expect(screen.getByRole('button', { name: 'Review Alpha' })).not.toHaveClass('ant-btn-primary');
    expect(screen.getByRole('button', { name: 'Details Alpha' })).not.toHaveClass('ant-btn-primary');
  });

  test('a host can force a filled action', () => {
    wrap(<LariRowActions rowLabel="Alpha" actions={[{ key: 'a', label: 'Open', variant: 'filled', onClick: noop }]} />);
    expect(screen.getByRole('button', { name: 'Open Alpha' })).toHaveClass('ant-btn-primary');
  });
});
