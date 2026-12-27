import React from 'react';
import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { ApprovalChanges, ApprovalRequest } from '../../../../dist/features/approvals/ApprovalChanges.js';

describe('what an approval shows', () => {
  it('lists each change with the value before and after', () => {
    render(<ApprovalChanges changes={[{ field: 'name', before: 'Old', after: 'New' }]} />);

    expect(screen.getByRole('row', { name: 'Name Old New' })).toBeInTheDocument();
  });

  it('says the request, or that none was recorded', () => {
    const { rerender } = render(<ApprovalRequest request="rename the offer" />);
    expect(screen.getByText(/rename the offer/)).toBeInTheDocument();

    rerender(<ApprovalRequest />);
    expect(screen.getByText(/No request recorded/)).toBeInTheDocument();
  });
});
