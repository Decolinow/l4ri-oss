import React from 'react';
import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { LariUserLabel } from '../../../../dist/design-system/components/LariUserLabel.js';
import { describeUser, isRawUserId, userLabelText } from '../../../../dist/utils/userLabels.js';

const ID = '01a2191d-7f0e-4c11-9d7e-2f4d9a1b3c55';
const users = [{ userId: ID, displayName: 'Ada Lovelace', userName: 'ada' }, { userId: 'u2', displayName: '', userName: 'grace' }];

describe('describeUser', () => {
  it('prefers the name the server resolved, then the display name, then the user name', () => {
    expect(describeUser(ID, users, 'Server Name').text).toBe('Server Name');
    expect(describeUser(ID, users).text).toBe('Ada Lovelace');
    expect(describeUser('u2', users).text).toBe('grace');
  });

  it('labels a raw id that cannot be named as an unknown user with the short id as the hint', () => {
    const label = describeUser('99999999-0000-4c11-9d7e-2f4d9a1b3c55', users);
    expect(label).toEqual({ text: 'Unknown user', hint: 'User 99999999', known: false });
    expect(describeUser(ID, undefined).text).toBe('Unknown user');
    expect(describeUser('0123456789abcdef01234567', []).text).toBe('Unknown user');
  });

  it('keeps a value that is already readable and drops an empty one', () => {
    expect(describeUser('system').text).toBe('system');
    expect(describeUser('ada@example.com').text).toBe('ada@example.com');
    expect(describeUser('  ').text).toBe('');
    expect(userLabelText(null)).toBe('');
    expect(isRawUserId(ID)).toBe(true);
    expect(isRawUserId('system')).toBe(false);
  });
});

describe('LariUserLabel', () => {
  it('shows the display name, never the id', () => {
    render(<LariUserLabel userId={ID} users={users} />);
    expect(screen.getByTestId('user-label').textContent).toBe('Ada Lovelace');
    expect(document.body.textContent).not.toContain(ID);
  });

  it('shows "Unknown user" for a deleted account and the short id in a tooltip', async () => {
    const deleted = '99999999-0000-4c11-9d7e-2f4d9a1b3c55';
    render(<LariUserLabel userId={deleted} users={users} />);
    const label = screen.getByTestId('user-label');
    expect(label.textContent).toBe('Unknown user');
    expect(document.body.textContent).not.toContain(deleted);
    fireEvent.mouseEnter(label);
    await waitFor(() => expect(screen.getByRole('tooltip').textContent).toBe('User 99999999'));
  });

  it('renders the fallback, or nothing, without an id', () => {
    const { container, rerender } = render(<LariUserLabel userId={null} fallback="—" />);
    expect(container.textContent).toBe('—');
    rerender(<LariUserLabel userId="" />);
    expect(container.textContent).toBe('');
  });
});
