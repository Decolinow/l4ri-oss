// The names that the pictures show instead of the names of the real-test base data (`lari-demo-*`, `lari_demo_*` and the `fixture:` markers). The live stack keeps the real names
// (the real tests find their fixtures by them and by the marker), so the harness replaces them in the text of every page before it is photographed, like the account of the
// administrator (see demo-account.mjs). The product is open source: the pictures must look like an installation of a company, not of a test round. No dependency.

/** [real name, shown name]. A shorter name that is the beginning of a longer one comes after it (see {@link nameMasks}). */
export const DISPLAY_NAMES = [
  ['lari-demo-docs-assistant-anthropic', 'Claude Docs Assistant'],
  ['lari-demo-docs-assistant-google-gemini', 'Gemini Docs Assistant'],
  ['lari-demo-docs-assistant-openrouter', 'OpenRouter Docs Assistant'],
  ['lari-demo-docs-assistant', 'Docs Assistant'],
  ['lari-demo-ops-assistant', 'Support Ops'],
  ['lari-demo-triage', 'Support Triage'],
  ['lari-demo-analyst', 'Sales Analyst'],
  ['lari-demo-extractor', 'Contract Extractor'],
  ['lari-demo-minimal', 'Quick Answers'],
  ['lari-demo-graph-boosted', 'Product Docs (graph)'],
  ['lari-demo-memory-policy', 'Customer memory policy'],
  ['lari-demo-escalation-protocol', 'Escalation protocol'],
  ['lari-demo-desk-facts', 'Support desk facts'],
  ['lari-demo-support-tone', 'Support tone'],
  ['lari-demo-ranking', 'Billing FAQ'],
  ['lari-demo-docs', 'Product Docs'],
  ['lari_demo_weather', 'northwind_weather'],
  ['lari_demo_echo_approval', 'northwind_order_lookup'],
  ['lari_demo_echo_background', 'northwind_notify_team'],
  ['lari_demo_mcp_learn', 'northwind_docs_mcp'],
];

/** The pairs for the page walker, the longest real name first so that `lari-demo-docs` never eats the beginning of `lari-demo-docs-assistant`. */
export const nameMasks = () => [...DISPLAY_NAMES].sort((a, b) => b[0].length - a[0].length);

/** The regular expressions run first (the vector store names of the two collections, the phrase of the test round, the fixture markers). The fixture markers of the description (` [fixture:<12 hex>]`, removed), of a tag (`fixture:<12 hex>`, shown as a plain tag) and the bare tag `lari-demo`. */
export const MARKER_MASKS = [
  [/lari-[a-z0-9-]+?-lari-demo-docs-[0-9a-f]{32}/g, 'northwind-product-docs'], [/lari-[a-z0-9-]+?-lari-demo-ranking-[0-9a-f]{32}/g, 'northwind-billing-faq'],
  [/Seven tiny documents with known gold passages and an importance pair: the ranking scenarios compare policies on it.?/g, 'Questions and answers about invoices, payment terms and refunds.'],
  [/s*Stable base data of the real-world validation.?/g, ''],[/\s*\[fixture:[0-9a-f]{12}\]/g, ''], [/fixture:[0-9a-f]{12}/g, 'catalog'], [/(?<![w-])lari-demo(?![w-])/g, 'support']];

/** Applies both lists to a text (the page walker does the same on every text node). */
export const maskNames = (text) => nameMasks().reduce((t, [a, b]) => t.split(a).join(b), MARKER_MASKS.reduce((t, [re, to]) => t.replace(re, to), text));
