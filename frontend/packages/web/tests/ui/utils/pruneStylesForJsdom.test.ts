import { afterEach, describe, expect, it } from 'vitest';
import { pruneStylesForJsdom } from '../pruneStylesForJsdom';

const styles: HTMLStyleElement[] = [];
function addStyle(css: string) {
  const style = document.createElement('style');
  style.textContent = css;
  document.head.appendChild(style);
  styles.push(style);
  return style;
}
const selectors = (style: HTMLStyleElement) =>
  Array.from((style.sheet as CSSStyleSheet).cssRules).map((rule) => (rule as CSSStyleRule).selectorText);

afterEach(() => {
  styles.splice(0).forEach((style) => style.remove());
  document.body.innerHTML = '';
});

describe('pruneStylesForJsdom', () => {
  it('keeps only the rules a test can observe, also inside a media rule', () => {
    const style = addStyle('.a { color: red } .b { display: none } .c { visibility: hidden } .d { pointer-events: none }'
      + ' .e { opacity: 0 } @media screen { .f { margin: 0 } .g { display: none } }');
    pruneStylesForJsdom(document);
    expect(selectors(style).filter(Boolean)).toEqual(['.b', '.c', '.d', '.e']);
    const media = (style.sheet as CSSStyleSheet).cssRules[4] as CSSMediaRule;
    expect(Array.from(media.cssRules).map((rule) => (rule as CSSStyleRule).selectorText)).toEqual(['.g']);
  });

  it('leaves the computed values a query reads as they were', () => {
    addStyle('.panel { display: none; color: red } .panel.open { display: block } .ghost { visibility: hidden }');
    document.body.innerHTML = '<div class="panel"></div><div class="panel open"></div><div class="ghost"><span></span></div>';
    const [closed, open] = Array.from(document.querySelectorAll('.panel'));
    expect(window.getComputedStyle(closed!).display).toBe('none');
    expect(window.getComputedStyle(open!).display).toBe('block');
    expect(window.getComputedStyle(document.querySelector('.ghost span')!).visibility).toBe('hidden');
  });

  it('prunes a style element again after its text is rewritten', () => {
    const style = addStyle('.a { display: none }');
    pruneStylesForJsdom(document);
    style.textContent = '.a { color: red } .b { display: none }';
    pruneStylesForJsdom(document);
    expect(selectors(style)).toEqual(['.b']);
  });
});
