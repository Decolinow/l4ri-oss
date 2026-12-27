import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { FrontendHostProvider } from '../../../../src/app/frontend/frontendHostContext';
import { FrontendModuleRegistry } from '../../../../src/app/frontend/frontendModuleRegistry';
import { SpendTabs } from '../../../../src/features/spend/SpendTabs';

const registry = new FrontendModuleRegistry([]);
const context = { tenantId: 't', roles: ['Administrator'], permissions: [], enabledBackendModules: [] };

describe('SpendTabs', () => {
  it('offers the model prices as a tab of the Spend page', () => {
    const onNavigate = vi.fn();
    render(
      <FrontendHostProvider value={{ context, path: '/admin/analytics', registry }}>
        <SpendTabs active="analytics" onNavigate={onNavigate} />
      </FrontendHostProvider>,
    );
    fireEvent.click(screen.getByRole('tab', { name: 'Model prices' }));
    expect(onNavigate).toHaveBeenCalledWith('/admin/pricing');
  });
});
