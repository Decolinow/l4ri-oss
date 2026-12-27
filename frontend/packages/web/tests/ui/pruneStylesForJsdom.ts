/**
 * jsdom computes a style by matching every rule of every style sheet against the element and each of its ancestors, and its
 * selector engine keeps only 1000 compiled selectors. Ant Design injects more than that, so every match compiled its selector
 * again and `getComputedStyle` (used by `getByRole` and axe) took most of a test's time.
 *
 * The queries only read whether an element is displayed, visible, opaque and reachable by the pointer, so the rules that
 * declare none of these are deleted from the sheets. A rewritten `<style>` element gets a new sheet and is pruned again.
 * A test that asserts any other computed property must extend this list.
 */
const READ_BY_TESTS = ['display', 'visibility', 'opacity', 'pointer-events'];
const pruned = new WeakSet<CSSStyleSheet>();

function prune(owner: CSSStyleSheet | CSSGroupingRule): void {
  for (let index = owner.cssRules.length - 1; index >= 0; index -= 1) {
    const rule = owner.cssRules[index] as CSSStyleRule & CSSMediaRule;
    if (rule.media) prune(rule);
    else if (!rule.style || !READ_BY_TESTS.some((property) => rule.style.getPropertyValue(property) !== '')) owner.deleteRule(index);
  }
}

export function pruneStylesForJsdom(document: Document): void {
  for (const sheet of Array.from(document.styleSheets)) {
    if (pruned.has(sheet)) continue;
    prune(sheet);
    pruned.add(sheet);
  }
}
