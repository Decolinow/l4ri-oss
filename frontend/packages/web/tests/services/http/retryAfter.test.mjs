import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { parseRetryAfter } from '../../../dist/services/http/retryAfter.js';

describe('parseRetryAfter', () => {
  it('returns null when the header is missing', () => {
    assert.equal(parseRetryAfter(null), null);
  });

  it('parses the delay-seconds form relative to now', () => {
    const now = new Date('2026-08-02T12:00:00Z');
    const result = parseRetryAfter('120', now);
    assert.equal(result?.toISOString(), '2026-08-02T12:02:00.000Z');
  });

  it('parses the HTTP-date form', () => {
    const result = parseRetryAfter('Wed, 21 Oct 2026 07:28:00 GMT');
    assert.equal(result?.toISOString(), '2026-10-21T07:28:00.000Z');
  });

  it('returns null for an unparsable value', () => {
    assert.equal(parseRetryAfter('not-a-date-or-number'), null);
  });
});
