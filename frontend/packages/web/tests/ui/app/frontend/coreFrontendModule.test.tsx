import React from 'react';
import { expect, test } from 'vitest';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import { coreFrontendModule } from '../../../../dist/app/frontend/coreFrontendModule.js';
import type { FrontendContext } from '../../../../dist/app/frontend/frontendContracts.js';

const context: FrontendContext = {
  tenantId: 'tenant-a',
  roles: [],
  permissions: [],
  enabledBackendModules: [],
};

test('makes run history navigable and keeps each trace under its menu entry', () => {
  const registry = new FrontendModuleRegistry([coreFrontendModule]);
  const runsItem = registry.getNavigation(context)
    .flatMap((group) => group.items)
    .find((item) => item.routeId === 'run-history');

  expect(registry.errors).toEqual([]);
  expect(runsItem?.label).toBe('Run history');
  expect(registry.getNavigation(context).find((group) => group.items.some((item) => item.routeId === 'run-history'))?.label).toBe('Knowledge & AI');
  expect(registry.resolveRoute('/runs', context)?.route.id).toBe('run-history');
  expect(registry.resolveRoute('/runs/run-123', context)?.route.id).toBe('run-trace');
  expect(registry.resolveNavigationRouteId('/runs/run-123', context)).toBe('run-history');
  expect(registry.getNavigationTrail('/runs/run-123', context)).toEqual([
    { label: 'Knowledge & AI' },
    { label: 'Run history', path: '/runs' },
  ]);
});

test('opens a chat conversation from /chat/:sessionId and keeps / for a new one', () => {
  const registry = new FrontendModuleRegistry([coreFrontendModule]);

  expect(registry.errors).toEqual([]);
  expect(registry.resolveRoute('/', context)?.route.id).toBe('workspace-chat');
  const linked = registry.resolveRoute('/chat/session-42', context);
  expect(linked?.route.id).toBe('workspace-chat-session');
  expect(linked?.params).toEqual({ sessionId: 'session-42' });
});

test('keeps the chat reachable at /chat for a host that gives the root address to another landing route', () => {
  const registry = new FrontendModuleRegistry([coreFrontendModule]);

  expect(registry.errors).toEqual([]);
  expect(registry.resolveRoute('/chat', context)?.route.id).toBe('workspace-chat-new');
  expect(registry.resolveRoute('/chat', context)?.route.layout ?? 'workspace').toBe('workspace');
});
