import { describe, expect, it } from 'vitest';
import { browserName } from './SecurityAuditAdminPanel';

describe('browserName', () => {
  it('calls a program an application, and keeps naming browsers', () => {
    expect(browserName('node')).toBe('Application');
    expect(browserName('Mozilla/5.0 (Windows NT 10.0) Chrome/130.0 Safari/537.36')).toBe('Chrome · Windows');
  });
});
