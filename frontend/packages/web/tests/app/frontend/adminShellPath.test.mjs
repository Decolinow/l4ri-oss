import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { applyLegacyAdminRedirect, legacyAdminRedirect, resolveShellPath } from '../../../dist/app/frontend/adminFrontendRouteManifest.js';

describe('resolveShellPath', () => {
  it('maps the query form of an admin tab to the canonical route', () => {
    assert.equal(resolveShellPath('/admin', '?tab=users'), '/admin/users');
    assert.equal(resolveShellPath('/admin/', '?tab=security-audit'), '/admin/security-audit');
    assert.equal(resolveShellPath('/admin', '?tab=rag&x=1'), '/admin/rag');
    // The old Tenants tab of System is now its own screen: its deep link resolves to the new route.
    assert.equal(resolveShellPath('/admin', '?tab=tenants'), '/admin/tenants');
    // Model pricing was merged into the single Pricing screen; its old deep link resolves to it.
    assert.equal(resolveShellPath('/admin', '?tab=model-pricing'), '/admin/pricing');
  });

  it('keeps System sub-views, unknown tabs and the plain console on /admin', () => {
    assert.equal(resolveShellPath('/admin', '?tab=context'), '/admin');
    assert.equal(resolveShellPath('/admin', '?tab=regional'), '/admin');
    assert.equal(resolveShellPath('/admin', '?tab=images'), '/admin');
    assert.equal(resolveShellPath('/admin', '?tab=status'), '/admin');
    assert.equal(resolveShellPath('/admin', '?tab=nope'), '/admin');
    assert.equal(resolveShellPath('/admin', '?tab=settings'), '/admin');
    assert.equal(resolveShellPath('/admin', ''), '/admin');
  });

  it('leaves every other path alone', () => {
    assert.equal(resolveShellPath('/admin/users', '?tab=agents'), '/admin/users');
    assert.equal(resolveShellPath('/chat', '?tab=users'), '/chat');
  });
});

describe('legacyAdminRedirect', () => {
  it('sends the removed Graph screen to the Entities mode of the RAG Graph tab', () => {
    assert.equal(legacyAdminRedirect('/admin/graph', ''), '/admin/rag?view=graph&mode=entities');
    assert.equal(legacyAdminRedirect('/admin/graph/', ''), '/admin/rag?view=graph&mode=entities');
    assert.equal(legacyAdminRedirect('/admin', '?tab=graph'), '/admin/rag?view=graph&mode=entities');
  });

  it('keeps the entity of an old explorer link, encoded', () => {
    assert.equal(legacyAdminRedirect('/admin/graph', '?entity=e-1'), '/admin/rag?view=graph&mode=entities&entity=e-1');
    assert.equal(legacyAdminRedirect('/admin/graph', '?entity=a%20b%2Fc'), '/admin/rag?view=graph&mode=entities&entity=a+b%2Fc');
    assert.equal(legacyAdminRedirect('/admin/graph', `?entity=${'x'.repeat(201)}`), '/admin/rag?view=graph&mode=entities');
  });

  it('leaves every current address alone', () => {
    assert.equal(legacyAdminRedirect('/admin/rag', '?view=graph'), null);
    assert.equal(legacyAdminRedirect('/admin', '?tab=rag'), null);
    assert.equal(legacyAdminRedirect('/admin/graphs', ''), null);
    assert.equal(legacyAdminRedirect('/chat', '?tab=graph'), null);
  });

  it('rewrites the browser address in place', () => {
    const calls = [];
    globalThis.window = {
      location: { pathname: '/admin/graph', search: '?entity=e-1' },
      history: { replaceState: (...args) => calls.push(args) },
    };
    try {
      assert.equal(applyLegacyAdminRedirect(), true);
      assert.deepEqual(calls, [[null, '', '/admin/rag?view=graph&mode=entities&entity=e-1']]);
      globalThis.window.location = { pathname: '/admin/rag', search: '' };
      assert.equal(applyLegacyAdminRedirect(), false);
      assert.equal(calls.length, 1);
    } finally {
      delete globalThis.window;
    }
  });
});
