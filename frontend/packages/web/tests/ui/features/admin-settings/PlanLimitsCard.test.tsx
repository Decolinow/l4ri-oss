import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/index.js';

const mocks = vi.hoisted(() => ({ apiFetch: vi.fn() }));

vi.mock('../../../../dist/app/AuthContext.js', () => ({
  useAuth: () => ({ apiFetch: mocks.apiFetch, refreshProfile: vi.fn() }),
}));

import { PlanLimitsCard } from '../../../../dist/features/admin-settings/PlanLimitsCard.js';

const limits = { maxPlanCostUsd: 10, maxPlanDuration: '1.00:00:00', taskStallTimeout: '00:30:00', questionTimeout: '1.00:00:00', plannerModel: 'planner' };
const settings = { defaults: limits, ceiling: {}, approvalMode: 'Always', version: 1 };

describe('PlanLimitsCard', () => {
  it('shows the save bar only after a change, and discards it', async () => {
    mocks.apiFetch.mockResolvedValue({ ok: true, status: 200, headers: new Headers(), json: async () => settings } as Response);
    render(<LariThemeProvider><PlanLimitsCard onNotice={vi.fn()} onError={vi.fn()} /></LariThemeProvider>);
    const model = await screen.findByLabelText('Planner model');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();

    fireEvent.change(model, { target: { value: 'another' } });
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled();

    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(model).toHaveValue('planner');
    expect(screen.queryByRole('button', { name: 'Save' })).toBeNull();
  });
});
