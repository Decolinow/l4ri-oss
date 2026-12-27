import React from 'react';
import { cleanup, render } from '@testing-library/react';
import { afterEach, beforeEach, expect, test } from 'vitest';
import {
  DocumentTitle,
  DocumentTitleProvider,
  resolveScreenTitle,
  useDocumentTitleScreen,
  useDocumentTitleSegment,
} from '../../../../dist/app/frontend/documentTitle.js';
import { FrontendModuleRegistry } from '../../../../dist/app/frontend/frontendModuleRegistry.js';
import type { FrontendContext, LariFrontendModule } from '../../../../dist/app/frontend/frontendContracts.js';

const EmptyScreen = () => null;
const context: FrontendContext = { tenantId: 't', roles: [], permissions: [], enabledBackendModules: [] };

const module: LariFrontendModule = {
  id: 'm',
  version: '1.0.0',
  label: 'M',
  navigationGroups: [{ id: 'g', label: 'Group' }],
  navigation: [{ id: 'reports-nav', label: 'Reports', group: 'g', routeId: 'reports' }],
  routes: [
    { id: 'reports', path: '/reports', screen: EmptyScreen },
    { id: 'report', path: '/reports/:id', screen: EmptyScreen, navigationRouteId: 'reports' },
    { id: 'titled', path: '/titled', screen: EmptyScreen, title: 'Custom title' },
    { id: 'bare', path: '/bare', screen: EmptyScreen },
  ],
};
const registry = new FrontendModuleRegistry([module]);

function Segment({ text }: { text?: string | null }) {
  useDocumentTitleSegment(text);
  return null;
}

beforeEach(() => { document.title = 'Original'; });
afterEach(() => { cleanup(); });

test('resolves the screen name: the route title, then its navigation entry, then the parent entry of a detail route', () => {
  expect(resolveScreenTitle(registry, '/titled', context)).toBe('Custom title');
  expect(resolveScreenTitle(registry, '/reports', context)).toBe('Reports');
  expect(resolveScreenTitle(registry, '/reports/42', context)).toBe('Reports');
  expect(resolveScreenTitle(registry, '/bare', context)).toBeUndefined();
  expect(resolveScreenTitle(registry, '/nowhere', context)).toBeUndefined();
});

test('sets "<Screen> · Lari" and restores the previous title when it unmounts', () => {
  const view = render(<DocumentTitleProvider><DocumentTitle screen="Reports" /></DocumentTitleProvider>);
  expect(document.title).toBe('Reports · Lari');
  view.unmount();
  expect(document.title).toBe('Original');
});

test('follows the screen and uses the host base name', () => {
  const view = render(<DocumentTitleProvider base="Acme"><DocumentTitle screen="Reports" /></DocumentTitleProvider>);
  expect(document.title).toBe('Reports · Acme');
  view.rerender(<DocumentTitleProvider base="Acme"><DocumentTitle screen="Billing" /></DocumentTitleProvider>);
  expect(document.title).toBe('Billing · Acme');
  view.rerender(<DocumentTitleProvider base="Acme"><DocumentTitle /></DocumentTitleProvider>);
  expect(document.title).toBe('Acme');
});

test('a host segment goes between the screen and the base name and leaves when its component does', () => {
  const view = render(
    <DocumentTitleProvider>
      <DocumentTitle screen="Reports" />
      <Segment text="Northwind" />
    </DocumentTitleProvider>,
  );
  expect(document.title).toBe('Reports · Northwind · Lari');
  view.rerender(
    <DocumentTitleProvider>
      <DocumentTitle screen="Reports" />
      <Segment text="Contoso" />
    </DocumentTitleProvider>,
  );
  expect(document.title).toBe('Reports · Contoso · Lari');
  view.rerender(
    <DocumentTitleProvider>
      <DocumentTitle screen="Reports" />
    </DocumentTitleProvider>,
  );
  expect(document.title).toBe('Reports · Lari');
});

test('ignores an empty or blank segment', () => {
  render(
    <DocumentTitleProvider>
      <DocumentTitle screen="Reports" />
      <Segment text="  " />
      <Segment text={null} />
    </DocumentTitleProvider>,
  );
  expect(document.title).toBe('Reports · Lari');
});

test('keeps segments in the order they appeared', () => {
  render(
    <DocumentTitleProvider>
      <DocumentTitle screen="Reports" />
      <Segment text="One" />
      <Segment text="Two" />
    </DocumentTitleProvider>,
  );
  expect(document.title).toBe('Reports · One · Two · Lari');
});

test('a segment outside the provider does nothing', () => {
  render(<Segment text="Alone" />);
  expect(document.title).toBe('Original');
});

function OwnName({ text }: { text?: string | null }) {
  useDocumentTitleScreen(text);
  return null;
}

test('a screen names itself in place of the route name, and the route name returns when it stops', () => {
  const tree = (own?: string) => (
    <DocumentTitleProvider>
      <DocumentTitle screen="Reports" />
      <Segment text="Northwind" />
      {own !== undefined && <OwnName text={own} />}
    </DocumentTitleProvider>
  );
  const view = render(tree('Quarterly report'));
  expect(document.title).toBe('Quarterly report · Northwind · Lari');
  view.rerender(tree('  '));
  expect(document.title).toBe('Reports · Northwind · Lari');
  view.rerender(tree('Annual report'));
  expect(document.title).toBe('Annual report · Northwind · Lari');
  view.rerender(tree());
  expect(document.title).toBe('Reports · Northwind · Lari');
});
