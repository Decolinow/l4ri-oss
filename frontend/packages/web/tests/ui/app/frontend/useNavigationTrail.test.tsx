import React from 'react';
import { renderHook } from '@testing-library/react';
import { expect, test } from 'vitest';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import { useNavigationTrail } from '../../../../dist/app/frontend/useNavigationTrail.js';
import type { FrontendContext, LariFrontendModule } from '../../../../dist/app/frontend/frontendContracts.js';

const Screen = () => null;
const modules: readonly LariFrontendModule[] = [{
  id: 'ops',
  version: '1.0.0',
  label: 'Operations',
  navigationGroups: [{ id: 'ops', label: 'Operations', sections: [{ id: 'governance', label: 'Governance' }] }],
  routes: [
    { id: 'ops-audit', path: '/ops/audit', screen: Screen },
    { id: 'ops-entry', path: '/ops/audit/:entryId', screen: Screen, navigationRouteId: 'ops-audit' },
  ],
  navigation: [{ id: 'ops-audit-nav', label: 'Audit', group: 'ops', section: 'governance', routeId: 'ops-audit' }],
}];
const context: FrontendContext = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };
const registry = new FrontendModuleRegistry(modules);

function trailFor(path: string, withRegistry = true) {
  const wrapper = ({ children }: { children: React.ReactNode }) => (
    <FrontendHostProvider value={{ context, path, registry: withRegistry ? registry : undefined }}>
      {children}
    </FrontendHostProvider>
  );
  return renderHook(() => useNavigationTrail(), { wrapper }).result.current;
}

test('returns the labels of the active route as breadcrumb items', () => {
  expect(trailFor('/ops/audit')).toEqual([{ label: 'Operations' }, { label: 'Governance' }, { label: 'Audit' }]);
});

test('a detail route resolves to its parent navigation item with a link back to it', () => {
  expect(trailFor('/ops/audit/e-1')).toEqual([
    { label: 'Operations' },
    { label: 'Governance' },
    { label: 'Audit', path: '/ops/audit' },
  ]);
});

test('is empty without a host registry or for an unknown path', () => {
  expect(trailFor('/ops/audit', false)).toEqual([]);
  expect(trailFor('/missing')).toEqual([]);
});

test('returns a stable array while the path and registry do not change', () => {
  const wrapper = ({ children }: { children: React.ReactNode }) => (
    <FrontendHostProvider value={{ context, path: '/ops/audit', registry }}>{children}</FrontendHostProvider>
  );
  const { result, rerender } = renderHook(() => useNavigationTrail(), { wrapper });
  const first = result.current;
  rerender();
  expect(result.current).toBe(first);
});
