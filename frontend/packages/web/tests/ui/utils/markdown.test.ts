import { describe, expect, it } from 'vitest';
import { markdownToHtml } from '../../../dist/utils/markdown.js';

describe('markdownToHtml', () => {
  it('converts markdown to sanitized html', () => {
    const markdown = '# Hello\nThis is **bold** and [link](https://example.com)';
    const html = markdownToHtml(markdown);
    expect(html).toContain('<h1>Hello</h1>');
    expect(html).toContain('<strong>bold</strong>');
    expect(html).toContain('<a href="https://example.com">link</a>');
  });

  it('handles tables', () => {
    const markdown = '| Col1 | Col2 |\n|------|------|\n| Val1 | Val2 |';
    const html = markdownToHtml(markdown);
    expect(html).toContain('<table>');
    expect(html).toContain('<th>Col1</th>');
    expect(html).toContain('<td>Val1</td>');
  });

  it('sanitizes malicious html', () => {
    const markdown = 'Click [here](javascript:alert("XSS")) or <script>alert("XSS")</script>';
    const html = markdownToHtml(markdown);
    expect(html).not.toContain('<script>');
    expect(html).not.toContain('javascript:');
  });

  it('returns an empty string for empty input', () => {
    expect(markdownToHtml('')).toBe('');
  });
});
