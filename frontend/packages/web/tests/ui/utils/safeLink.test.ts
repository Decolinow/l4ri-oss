import { describe, expect, it } from 'vitest';
import { safeLinkHref } from '../../../dist/utils/safeLink.js';

describe('safeLinkHref', () => {
  it.each([
    ['https://example.org/a?b=1', 'https://example.org/a?b=1'],
    ['  http://example.org  ', 'http://example.org/'],
    ['mailto:someone@example.org', 'mailto:someone@example.org'],
    ['tel:+5511999990000', 'tel:+5511999990000'],
    ['HTTPS://EXAMPLE.ORG', 'https://example.org/'],
  ])('allows %s', (input, expected) => {
    expect(safeLinkHref(input)).toBe(expected);
  });

  it.each([
    'javascript:alert(1)',
    'JavaScript:alert(1)',
    ' javascript:alert(1)',
    'java\tscript:alert(1)',
    'java\nscript:alert(1)',
    'data:text/html,<script>alert(1)</script>',
    'vbscript:msgbox(1)',
    'file:///etc/passwd',
    'ftp://example.org/x',
    '//example.org/x',
    '/relative/path',
    'example.org',
    'https://exa mple.org',
    '',
    '   ',
  ])('refuses %j', (input) => {
    expect(safeLinkHref(input)).toBeNull();
  });

  it('refuses a missing value', () => {
    expect(safeLinkHref(null)).toBeNull();
    expect(safeLinkHref(undefined)).toBeNull();
  });
});
