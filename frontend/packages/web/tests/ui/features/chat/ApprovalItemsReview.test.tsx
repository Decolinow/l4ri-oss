import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ApprovalAttestationFields, approvalComplete } from '../../../../dist/features/approvals/ApprovalAttestationFields.js';
import type { ApprovalRequirement } from '../../../../dist/types/index.js';

const requirement: ApprovalRequirement = {
  title: 'Review',
  fields: [{ name: 'facts', label: 'Facts', type: 'Items', required: false }],
};
const args = { facts: [{ personId: 'p-1', factText: 'Likes tea' }, { personId: 'p-2', factText: 'Lives in Recife' }] };

describe('item review of an approval', () => {
  it('shows every item without ids and records the dropped one', () => {
    const onChange = vi.fn();
    render(<ApprovalAttestationFields requirement={requirement} values={{}} onChange={onChange} arguments={args} />);

    expect(screen.queryByText(/p-1/)).toBeNull();
    fireEvent.click(screen.getByRole('checkbox', { name: 'Lives in Recife' }));

    expect(onChange).toHaveBeenCalledWith({ facts: '1' });
  });

  it('can be approved without dropping anything', () => {
    expect(approvalComplete(requirement, {})).toBe(true);
  });
});

describe('statements of an approval', () => {
  it('shows each statement and option with its text', () => {
    render(<ApprovalAttestationFields
      requirement={{ title: 'Review', fields: [{ name: 'who', label: 'Who is in the picture?', type: 'Choice', options: [{ value: 'self', label: 'Me' }] }] }}
      values={{}}
      onChange={vi.fn()}
    />);

    expect(screen.getByRole('radiogroup', { name: 'Who is in the picture?' })).toBeInTheDocument();
    expect(screen.getByText('Me')).toBeInTheDocument();
  });
});
