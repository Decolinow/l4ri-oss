import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { TaskBudgetField } from './AgentAdvancedSettings';
import { buildAdvancedFields, emptyAdvanced } from './agentAdvanced';

describe('the task budget, kept in the technical details of the agent editor', () => {
  it('hands the typed value to the draft', () => {
    const onChange = vi.fn();
    render(<TaskBudgetField value={emptyAdvanced} onChange={onChange} />);

    const field = screen.getByRole('spinbutton');
    fireEvent.change(field, { target: { value: '50000' } });
    fireEvent.blur(field);

    expect(onChange).toHaveBeenCalledWith({ ...emptyAdvanced, taskBudgetTokens: 50000 });
  });

  it('is saved with the agent', () => {
    expect(buildAdvancedFields({ ...emptyAdvanced, taskBudgetTokens: 50000 }, undefined, false)).toMatchObject({ taskBudgetTokens: 50000 });
  });
});
