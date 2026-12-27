import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { FrontendHostProvider } from '../../app/frontend/frontendHostContext';
import { FrontendModuleRegistry } from '../../app/frontend/frontendModuleRegistry';
import { SpendTabs } from './SpendTabs';

const registry = new FrontendModuleRegistry([{
  id: 'brands', version: '1', label: 'Brands', navigation: [], routes: [],
  spendTabs: [{ id: 'brands', label: 'By brand', path: '/spend' }],
}]);
const context = { tenantId: 't', roles: ['Administrator'], permissions: [], enabledBackendModules: [] };

describe('SpendTabs', () => {
  it('shows what was spent, the limits and what a module adds, each at its own address', () => {
    const onNavigate = vi.fn();
    render(
      <FrontendHostProvider value={{ context, path: '/admin/analytics', registry }}>
        <SpendTabs active="analytics" onNavigate={onNavigate} />
      </FrontendHostProvider>,
    );
    fireEvent.click(screen.getByRole('tab', { name: 'By brand' }));
    expect(screen.getByRole('tab', { name: 'Limits' })).toBeTruthy();
    expect(onNavigate).toHaveBeenCalledWith('/spend');
  });
});
