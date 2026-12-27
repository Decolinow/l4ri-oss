import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { DOMAIN_LABELS } from '../../../../src/features/home/types';

describe('what the console says in place of a host or a device value', () => {
  // A host answers its suggestions by who is on screen, so the application must not take them while it renders itself.
  it('reads the suggestions of the host when the chat renders', () => {
    const source = readFileSync(resolve(__dirname, '../../../../src/app/LariApplication.tsx'), 'utf8');
    expect(source).toContain('get suggestions() { return chatRef.current?.suggestions; }');
  });

  it('names the kinds of device in words', () => {
    expect(DOMAIN_LABELS.image_processing).toBe('Image recognition');
  });
});
