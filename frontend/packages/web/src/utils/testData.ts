/**
 * The one rule for what counts as test data, by name only: a whole word "QA", "TESTE", "EVAL" or "livetest", the words
 * "test only", a title that starts with "eval ", a harness or local generator run, or a command-line probe; also the names the test tooling
 * leaves behind (smoke runs, evaluation and disposable accounts, a "nao-existe" model id, a numbered tester, a formula probe).
 * The server applies the same words. The word "test" alone is not a mark: real content says it ("a taste test").
 */
const TEST_NAME = new RegExp('(?<![\\p{L}\\p{N}])(?:QA|TESTE|EVAL|LIVETEST|[Ll]ivetest|[Tt]est[- ]only)(?![\\p{L}\\p{N}])|^eval\\s|^[Hh]arness(?![\\p{L}\\p{N}])|^[Cc]omfy[Uu][Ii] local still(?![\\p{L}\\p{N}])|(?<![\\p{L}\\p{N}])(?:CLI|parent) probe(?![\\p{L}\\p{N}])|^(?:qa|teste)[-_]|^[Ll]ari-smoke(?![\\p{L}\\p{N}])|^Eval UI(?![\\p{L}\\p{N}])|^[Dd]isposable[-_ ](?:user|account|admin|member|viewer|tester)(?![\\p{L}])|^disposable-[a-z0-9-]*\\d|(?<![\\p{L}\\p{N}])nao-existe(?![\\p{L}\\p{N}])|^[A-Z]{2}\\d{1,3} Tester$|=HYPERLINK\\(|^Teste (?!A/B)(?=[A-Z0-9])|^PV\\d{1,3}(?![\\p{L}\\p{N}])|^(?:cli-sec|lari-demo-tmp)(?![\\p{L}\\p{N}])', 'u');

export const isTestName = (...names: (string | null | undefined)[]): boolean => names.some((name) => Boolean(name) && TEST_NAME.test(name!.trim()));

/**
 * For what a person wrote (a memory, a request, a rating comment, a reminder), only on screens with "Show tests": the names
 * above, and also "de teste", an "e2e" or bare "smoke" note, and a title ending in a first name followed by "Teste".
 */
const TEST_TEXT = /(?<![\p{L}\p{N}])[Dd]e teste(?![\p{L}\p{N}])|^e2e(?![\p{L}\p{N}])|^smoke$|(?<![\p{L}\p{N}])\p{Lu}\p{Ll}+ Teste$/u;

export const isTestText = (...texts: (string | null | undefined)[]): boolean =>
  isTestName(...texts) || texts.some((text) => Boolean(text) && TEST_TEXT.test(text!.trim()));

/** Brands the smoke runs leave behind carry "smoke" in their slug, on top of the test words above. */
export const isTestBrand = (brand: { name: string; slug?: string | null }): boolean =>
  isTestName(brand.name) || /(^|[-_ ])smoke([-_ ]|$)/i.test(`${brand.name} ${brand.slug ?? ''}`);

