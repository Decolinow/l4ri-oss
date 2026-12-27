import React from 'react';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { cleanup, render } from '@testing-library/react';
import { expect, test } from 'vitest';
import { LariThemeProvider } from '../../../../dist/design-system/theme/LariThemeProvider.js';
import { FrontendNavigationSidebar } from '../../../../dist/app/frontend/FrontendNavigationSidebar.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import type { FrontendContext, LariFrontendModule } from '../../../../dist/app/frontend/frontendContracts.js';

const NEW_NAMES = [
  'video', 'audio', 'production', 'channel', 'agenda', 'fraud',
  'finance', 'crm', 'studio', 'document', 'analytics', 'advanced-settings',
];

function declaredIconNames(): string[] {
  const source = readFileSync(resolve(process.cwd(), 'src/app/frontend/frontendContracts.ts'), 'utf8');
  const block = /export type FrontendNavigationIcon =([^;]+);/.exec(source)?.[1] ?? '';
  return Array.from(block.matchAll(/'([a-z-]+)'/g), (match) => match[1]);
}

function renderedIconLabel(name: string): string | null {
  const modules: readonly LariFrontendModule[] = [{
    id: 'm', version: '1.0.0', label: 'M',
    navigationGroups: [{ id: 'm', label: 'M', order: 1 }],
    navigation: [{ id: 'm-nav', label: 'Entry', group: 'm', routeId: 'm-home', icon: name as never }],
    routes: [{ id: 'm-home', path: '/m', screen: () => null }],
  }];
  const context: FrontendContext = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };
  const { container, unmount } = render(
    <LariThemeProvider>
      <FrontendHostProvider value={{ context, path: '/m', registry: new FrontendModuleRegistry(modules) }}>
        <FrontendNavigationSidebar navigate={() => undefined} />
      </FrontendHostProvider>
    </LariThemeProvider>,
  );
  const label = container.querySelector('a[href="/m"] .anticon, [role="menuitem"] .anticon[aria-label]')?.getAttribute('aria-label')
    ?? Array.from(container.querySelectorAll('.anticon')).map((node) => node.getAttribute('aria-label')).find((value) => value && value !== 'down' && value !== 'right' && value !== 'up' && value !== 'left') ?? null;
  unmount();
  cleanup();
  return label;
}

test('declares the twelve new icon names', () => {
  const names = declaredIconNames();
  NEW_NAMES.forEach((name) => expect(names).toContain(name));
  expect(new Set(names).size).toBe(names.length);
});

test('every declared icon name renders an icon, and no two names share one', () => {
  const labels = declaredIconNames().map((name) => [name, renderedIconLabel(name)] as const);
  labels.forEach(([name, label]) => expect(label, `icon for ${name}`).toBeTruthy());
  const newLabels = labels.filter(([name]) => NEW_NAMES.includes(name)).map(([, label]) => label);
  expect(new Set(newLabels).size).toBe(NEW_NAMES.length);
  const all = labels.map(([, label]) => label);
  expect(new Set(all).size).toBe(all.length);
});
