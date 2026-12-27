import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { RunLimitField } from './AgentRunLimitsFields';

describe('a run limit of an agent', () => {
  it('shows the value in force while empty', () => {
    render(<RunLimitField name="maxToolCalls" value={null} onChange={() => undefined} emptyHint="" ceiling={20} />);

    expect(screen.getByRole('spinbutton').getAttribute('placeholder')).toBe('20 · from your organization');
  });

  it('goes back to the organization value', () => {
    const onChange = vi.fn();
    render(<RunLimitField name="maxToolCalls" value={5} onChange={onChange} emptyHint="" ceiling={20} />);

    fireEvent.click(screen.getByRole('button', { name: 'Use the organization\'s' }));

    expect(onChange).toHaveBeenCalledWith(null);
  });

  it('calls the cost of one run a limit, not a ceiling', () => {
    render(<RunLimitField name="maxRunCostUsd" value={50} onChange={() => undefined} emptyHint="" ceiling={20} />);

    expect(screen.getByText(/your organization's limit\./)).toBeTruthy();
  });
});
