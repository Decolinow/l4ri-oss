import { readStylesheet } from '../../appStyles.mjs';

/**
 * jsdom has no layout and only a partial cascade, so a layout rule is checked against the markup a component really renders:
 * the value a style sheet declares for an element, by specificity and then order. Media queries and pseudo-elements are left out.
 */
export function declaredBy(...paths: string[]): (element: Element, property: string) => string | undefined {
  const style = document.createElement('style');
  style.textContent = paths.map((path) => readStylesheet(path)).join('\n');
  // The rules are read at once and the sheet removed, so it neither styles the test nor is pruned with the others.
  document.head.appendChild(style);
  const rules = Array.from(style.sheet!.cssRules).filter((rule): rule is CSSStyleRule => 'selectorText' in rule);
  style.remove();

  return (element, property) => {
    let value: string | undefined;
    let best = -1;
    for (const rule of rules) {
      const declared = rule.style.getPropertyValue(property);
      if (!declared) continue;
      for (const selector of rule.selectorText.split(',')) {
        if (selector.includes('::') || !element.matches(selector.trim())) continue;
        const weight = specificity(selector);
        if (weight >= best) {
          best = weight;
          value = declared;
        }
      }
    }
    return value;
  };
}

function specificity(selector: string): number {
  const ids = selector.match(/#[\w-]+/g)?.length ?? 0;
  const classes = selector.match(/\.[\w-]+|\[[^\]]*\]|:(?!not\b|where\b|is\b)[\w-]+/g)?.length ?? 0;
  const elements = selector.match(/(^|[\s>+~(])[a-z][\w-]*/gi)?.length ?? 0;
  return ids * 10000 + classes * 100 + elements;
}
