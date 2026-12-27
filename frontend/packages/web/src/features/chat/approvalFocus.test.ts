import { afterEach, describe, expect, it } from 'vitest';
import { focusComposerIfLost, focusIsFree } from './approvalFocus';

describe('approval focus', () => {
  afterEach(() => { document.body.innerHTML = ''; });

  it('leaves a person who is typing where they are', () => {
    document.body.innerHTML = '<textarea class="composer__input"></textarea>';
    const box = document.querySelector('textarea')!;
    box.focus();
    expect(focusIsFree()).toBe(true);
    box.value = 'half a sentence';
    expect(focusIsFree()).toBe(false);
  });

  it('puts a lost focus back in the message box', () => {
    document.body.innerHTML = '<textarea class="composer__input"></textarea>';
    focusComposerIfLost();
    expect(document.activeElement).toBe(document.querySelector('textarea'));
  });
});
