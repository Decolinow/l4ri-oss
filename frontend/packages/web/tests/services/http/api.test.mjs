import assert from 'node:assert/strict';
import { afterEach, describe, it } from 'node:test';

const originalApiUrl = process.env.REACT_APP_API_URL;
const hadWindow = Object.prototype.hasOwnProperty.call(globalThis, 'window');
const originalWindow = globalThis.window;

afterEach(() => {
  if (originalApiUrl === undefined) delete process.env.REACT_APP_API_URL;
  else process.env.REACT_APP_API_URL = originalApiUrl;

  if (hadWindow) globalThis.window = originalWindow;
  else delete globalThis.window;
});

describe('API_URL', () => {
  it('prefers the runtime config from config.js', async () => {
    process.env.REACT_APP_API_URL = 'http://localhost/environment/';
    globalThis.window = {
      __LARI_CONFIG__: { apiUrl: 'http://localhost/runtime/' },
    };

    const { API_URL } = await import('../../../dist/services/http/api.js?runtime-config');

    assert.equal(API_URL, 'http://localhost/runtime');
  });

  it('falls back to REACT_APP_API_URL when runtime config is absent', async () => {
    process.env.REACT_APP_API_URL = 'http://localhost/environment/';
    delete globalThis.window;

    const { API_URL } = await import('../../../dist/services/http/api.js?environment-config');

    assert.equal(API_URL, 'http://localhost/environment');
  });
});

describe('ApiRequestError and errorCause', () => {
  it('carries the response metadata and keeps the message', async () => {
    const { ApiRequestError } = await import('../../../dist/services/http/api.js?error-shape');

    const error = new ApiRequestError('Bad input', {
      status: 400,
      code: 'invalid',
      detail: 'Name is required.',
      traceId: 'abc',
      retryAfterSeconds: 5,
    });

    assert.ok(error instanceof Error);
    assert.equal(error.name, 'ApiRequestError');
    assert.equal(error.message, 'Bad input');
    assert.equal(error.status, 400);
    assert.equal(error.code, 'invalid');
    assert.equal(error.detail, 'Name is required.');
    assert.equal(error.traceId, 'abc');
    assert.equal(error.retryAfterSeconds, 5);
  });

  it('maps statuses to a cause', async () => {
    const { ApiRequestError, errorCause } = await import('../../../dist/services/http/api.js?error-cause');
    const cause = (status, extra = {}) => errorCause(new ApiRequestError('x', { status, ...extra }));

    assert.equal(cause(401), 'authentication-required');
    assert.equal(cause(403), 'permission-denied');
    assert.equal(cause(404), 'not-found');
    assert.equal(cause(0), 'unavailable');
    assert.equal(cause(408), 'unavailable');
    assert.equal(cause(429), 'unavailable');
    assert.equal(cause(500), 'unavailable');
    assert.equal(cause(503), 'unavailable');
    assert.equal(cause(400), 'unknown');
    assert.equal(cause(409), 'conflict');
  });

  it('detects a disabled module from the problem code or module name', async () => {
    const { ApiRequestError, errorCause } = await import('../../../dist/services/http/api.js?error-module');

    assert.equal(errorCause(new ApiRequestError('x', { status: 403, moduleName: 'Rag' })), 'module-disabled');
    assert.equal(errorCause(new ApiRequestError('x', { status: 403, code: 'module_not_enabled' })), 'module-disabled');
    assert.equal(errorCause(new ApiRequestError('x', { status: 404, code: 'module-disabled' })), 'module-disabled');
    assert.equal(errorCause(new ApiRequestError('x', { status: 403, code: 'forbidden' })), 'permission-denied');
  });

  it('classifies foreign errors', async () => {
    const { errorCause } = await import('../../../dist/services/http/api.js?error-foreign');

    assert.equal(errorCause(new TypeError('Failed to fetch')), 'unavailable');
    assert.equal(errorCause(new Error('boom')), 'unknown');
    assert.equal(errorCause('boom'), 'unknown');
    assert.equal(errorCause(undefined), 'unknown');
    assert.equal(errorCause({ status: 404 }), 'not-found');
  });
});

describe('friendlyErrorMessage', () => {
  it('replaces raw transport and status text with a cause and a next step', async () => {
    const { ApiRequestError, friendlyErrorMessage } = await import('../../../dist/services/http/apiError.js?friendly');

    assert.match(friendlyErrorMessage(new TypeError('Failed to fetch'), 'x'), /Check that it is running and try again/);
    assert.match(friendlyErrorMessage(new ApiRequestError('Failed to start the run (503).', { status: 503 }), 'x'), /service is unavailable/);
    assert.match(friendlyErrorMessage(new ApiRequestError('Unauthorized', { status: 401 }), 'x'), /Sign in to continue/);
    assert.match(friendlyErrorMessage(new ApiRequestError('Forbidden', { status: 403 }), 'x'), /Ask an administrator for access/);
    assert.match(friendlyErrorMessage(new ApiRequestError('m', { status: 403, moduleName: 'Rag' }), 'x'), /Ask an administrator to enable it/);
  });

  it('keeps the original wording for rate limits, validation errors and other errors', async () => {
    const { ApiRequestError, friendlyErrorMessage } = await import('../../../dist/services/http/apiError.js?friendly-keep');

    assert.equal(friendlyErrorMessage(new ApiRequestError('Too many requests.', { status: 429 }), 'x'), 'Too many requests.');
    assert.equal(friendlyErrorMessage(new ApiRequestError('Name is required.', { status: 400 }), 'x'), 'Name is required.');
    assert.equal(friendlyErrorMessage(new Error('Authentication is required.'), 'x'), 'Authentication is required.');
    assert.equal(friendlyErrorMessage('boom', 'Fallback.'), 'Fallback.');
  });
});
