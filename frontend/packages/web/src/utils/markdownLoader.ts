export type MarkdownRenderer = (markdown: string) => string;

let renderer: MarkdownRenderer | null = null;
let loading: Promise<MarkdownRenderer> | null = null;

/** The renderer once it has loaded; null before that, so a caller can render synchronously when it can and wait when it cannot. */
export function getMarkdownRenderer(): MarkdownRenderer | null {
  return renderer;
}

/**
 * Loads the markdown parser and sanitiser (`./markdown`) on first use. The promise is shared; a failed load is forgotten so
 * the next call tries again.
 */
export function loadMarkdownRenderer(): Promise<MarkdownRenderer> {
  if (!loading) {
    loading = import('./markdown').then((module) => {
      renderer = module.markdownToHtml;
      return renderer;
    }).catch((error: unknown) => {
      loading = null;
      throw error;
    });
  }
  return loading;
}
