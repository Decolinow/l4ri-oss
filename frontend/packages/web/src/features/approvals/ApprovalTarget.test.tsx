import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { ApprovalTarget, hidesItsTarget } from './ApprovalTarget';

describe('what a memory deletion is about', () => {
  it('shows the memory', () => {
    render(<ApprovalTarget toolName="delete_memory" preview={{ lines: ['Likes short answers'], missing: false }} />);
    expect(screen.getByText('Likes short answers')).toBeInTheDocument();
  });

  it('cannot be approved without the text', () => {
    expect(hidesItsTarget('delete_memory', null)).toBe(true);
    expect(hidesItsTarget('delete_memory', { lines: [], missing: true })).toBe(true);
    expect(hidesItsTarget('send_email', null)).toBe(false);
  });
});
