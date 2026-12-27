import { afterEach, expect, test } from 'vitest';
import { readAdminNavigation, writeAdminNavigation } from '../../../../dist/pages/AdminPage/AdminPage.js';
import { pricingViewPath, ragViewPath, readPricingView, readRagNavigation } from '../../../../dist/pages/AdminPage/adminNavigation.js';

afterEach(() => {
  window.history.pushState(null, '', '/');
});

test('maps the old tenant query shortcut to the Tenants screen', () => {
  window.history.pushState(null, '', '/admin?tab=tenants');

  expect(readAdminNavigation()).toEqual({ tab: 'tenants', systemSubTab: 'settings' });
});

test('reads the Tenants and Pricing screens from their paths, and the old Model pricing address as Pricing', () => {
  window.history.pushState(null, '', '/admin/tenants');
  expect(readAdminNavigation()).toEqual({ tab: 'tenants', systemSubTab: 'settings' });

  window.history.pushState(null, '', '/admin/model-pricing');
  expect(readAdminNavigation()).toEqual({ tab: 'pricing', systemSubTab: 'settings' });

  window.history.pushState(null, '', '/admin?tab=model-pricing');
  expect(readAdminNavigation()).toEqual({ tab: 'pricing', systemSubTab: 'settings' });
});

test('maps the images query shortcut to the Images subtab of System', () => {
  window.history.pushState(null, '', '/admin?tab=images');

  expect(readAdminNavigation()).toEqual({ tab: 'settings', systemSubTab: 'images' });
});

test('maps the regional query shortcut to the Regional subtab of System', () => {
  window.history.pushState(null, '', '/admin?tab=regional');

  expect(readAdminNavigation()).toEqual({ tab: 'settings', systemSubTab: 'regional' });
});

test('serializes system subtabs as stable admin deep links', () => {
  writeAdminNavigation('settings', 'status');
  expect(window.location.pathname).toBe('/admin');
  expect(window.location.search).toBe('?tab=status');

  writeAdminNavigation('settings', 'regional');
  expect(window.location.search).toBe('?tab=regional');

  writeAdminNavigation('agents', 'settings');
  expect(window.location.search).toBe('?tab=agents');
});

test('reads and writes the Pricing view as a stable deep link', () => {
  window.history.pushState(null, '', '/admin/pricing');
  expect(readPricingView()).toBe('prices');
  window.history.pushState(null, '', '/admin/pricing?view=overrides');
  expect(readPricingView()).toBe('overrides');
  expect(readAdminNavigation()).toEqual({ tab: 'pricing', systemSubTab: 'settings' });
  window.history.pushState(null, '', '/admin/pricing?view=how');
  expect(readPricingView()).toBe('how');
  window.history.pushState(null, '', '/admin/pricing?view=nonsense');
  expect(readPricingView()).toBe('prices');
  window.history.pushState(null, '', '/admin?tab=model-pricing');
  expect(readPricingView()).toBe('prices');
  expect(pricingViewPath('prices')).toBe('/admin/pricing');
  expect(pricingViewPath('overrides')).toBe('/admin/pricing?view=overrides');
  expect(pricingViewPath('how')).toBe('/admin/pricing?view=how');
});

const COLLECTION = '11111111-1111-4111-8111-111111111111';
const DOCUMENT = '33333333-3333-4333-8333-333333333333';

test('reads and writes the RAG tab, collection, document and chunk as a stable deep link', () => {
  window.history.pushState(null, '', '/admin/rag');
  expect(readRagNavigation()).toEqual({ view: 'collections', graphMode: 'documents', collectionId: '', documentId: '', chunkIndex: null, entityId: '' });
  window.history.pushState(null, '', '/admin/rag?view=policies');
  expect(readRagNavigation().view).toBe('policies');
  window.history.pushState(null, '', `/admin/rag?view=graph&collection=${COLLECTION}&document=${DOCUMENT}&chunk=3`);
  expect(readRagNavigation()).toEqual({ view: 'graph', graphMode: 'documents', collectionId: COLLECTION, documentId: DOCUMENT, chunkIndex: 3, entityId: '' });
  expect(readAdminNavigation()).toEqual({ tab: 'rag', systemSubTab: 'settings' });

  expect(ragViewPath('collections')).toBe('/admin/rag');
  expect(ragViewPath('policies')).toBe('/admin/rag?view=policies');
  expect(ragViewPath('graph')).toBe('/admin/rag?view=graph');
  expect(ragViewPath('graph', { collectionId: COLLECTION })).toBe(`/admin/rag?view=graph&collection=${COLLECTION}`);
  expect(ragViewPath('graph', { collectionId: COLLECTION, documentId: DOCUMENT, chunkIndex: 0 }))
    .toBe(`/admin/rag?view=graph&collection=${COLLECTION}&document=${DOCUMENT}&chunk=0`);
  // A document without a collection and a chunk without a document are not written.
  expect(ragViewPath('graph', { documentId: DOCUMENT, chunkIndex: 2 })).toBe('/admin/rag?view=graph');
  expect(ragViewPath('graph', { collectionId: COLLECTION, chunkIndex: 2 })).toBe(`/admin/rag?view=graph&collection=${COLLECTION}`);
});

test('ignores a malformed RAG parameter', () => {
  window.history.pushState(null, '', '/admin/rag?view=nonsense&collection=x');
  expect(readRagNavigation()).toEqual({ view: 'collections', graphMode: 'documents', collectionId: '', documentId: '', chunkIndex: null, entityId: '' });
  window.history.pushState(null, '', `/admin/rag?view=graph&collection=nope&document=${DOCUMENT}&chunk=2`);
  expect(readRagNavigation()).toEqual({ view: 'graph', graphMode: 'documents', collectionId: '', documentId: '', chunkIndex: null, entityId: '' });
  window.history.pushState(null, '', `/admin/rag?view=graph&collection=${COLLECTION}&document=nope&chunk=2`);
  expect(readRagNavigation()).toEqual({ view: 'graph', graphMode: 'documents', collectionId: COLLECTION, documentId: '', chunkIndex: null, entityId: '' });
  for (const chunk of ['-1', 'abc', '1.5', '', '99999999']) {
    window.history.pushState(null, '', `/admin/rag?view=graph&collection=${COLLECTION}&document=${DOCUMENT}&chunk=${chunk}`);
    expect(readRagNavigation().chunkIndex).toBeNull();
  }
});

test('reads and writes the Entities mode of the RAG Graph tab', () => {
  expect(ragViewPath('graph', { graphMode: 'entities' })).toBe('/admin/rag?view=graph&mode=entities');
  expect(ragViewPath('graph', { entityId: 'e-1' })).toBe('/admin/rag?view=graph&mode=entities&entity=e-1');
  expect(ragViewPath('graph', { entityId: 'a b/c' })).toBe('/admin/rag?view=graph&mode=entities&entity=a+b%2Fc');
  // The entity wins over a collection: the two modes do not mix in one address.
  expect(ragViewPath('graph', { entityId: 'e-1', collectionId: COLLECTION })).toBe('/admin/rag?view=graph&mode=entities&entity=e-1');

  window.history.pushState(null, '', '/admin/rag?view=graph&mode=entities&entity=a%20b%2Fc');
  expect(readRagNavigation()).toEqual({ view: 'graph', graphMode: 'entities', collectionId: '', documentId: '', chunkIndex: null, entityId: 'a b/c' });
  expect(readAdminNavigation()).toEqual({ tab: 'rag', systemSubTab: 'settings' });
  // An entity parameter alone implies the mode; the mode alone has no entity.
  window.history.pushState(null, '', '/admin/rag?view=graph&entity=e-9');
  expect(readRagNavigation()).toMatchObject({ graphMode: 'entities', entityId: 'e-9' });
  window.history.pushState(null, '', '/admin/rag?view=graph&mode=entities');
  expect(readRagNavigation()).toMatchObject({ graphMode: 'entities', entityId: '' });
  // A too long entity id is ignored; the entity of another view is ignored.
  window.history.pushState(null, '', `/admin/rag?view=graph&entity=${'x'.repeat(201)}`);
  expect(readRagNavigation()).toMatchObject({ graphMode: 'documents', entityId: '' });
  window.history.pushState(null, '', '/admin/rag?view=policies&entity=e-1');
  expect(readRagNavigation()).toMatchObject({ view: 'policies', entityId: '' });
});

test('the removed /admin/graph address is no longer an admin tab', () => {
  window.history.pushState(null, '', '/admin/graph');
  expect(readAdminNavigation()).toEqual({ tab: 'settings', systemSubTab: 'settings' });
});
