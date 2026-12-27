/**
 * Display helpers of the RAG screens. Seed and test data can carry a `[fixture:...]` marker in a name or a description and a
 * `fixture` tag; they are bookkeeping for the data set, never product content, so the screens leave them out of what they show.
 */

import { t } from '../../i18n';

const FIXTURE_MARKER = /\s*\[fixture:[^\]]*\]/gi;

/** The text without its `[fixture:...]` markers (display only; the stored value is never rewritten). */
export function stripFixtureMarkers(text: string | null | undefined): string {
  return (text ?? '').replace(FIXTURE_MARKER, '').trim();
}

/** A generated record id such as `ch_01a2…` (32 hex digits). */
const RECORD_ID = /[a-z]+_[0-9a-f]{32}/i;

/** A collection a module keeps for itself is named after a record id: its description, without that id, names it instead. */
export function collectionTexts(name: string, description: string | null | undefined): { title: string; summary: string } {
  const summary = stripFixtureMarkers(description);
  if (!RECORD_ID.test(name)) return { title: stripFixtureMarkers(name), summary };
  const named = summary.replace(/\s+(of\s+)?[a-z]+_[0-9a-f]{32}/gi, '').trim();
  return { title: named ? t(named) : t('Automatic collection'), summary: t('Automatic collection') };
}

/** True for the bookkeeping tags of seed data (`fixture`, `fixture:abc`). */
export function isFixtureTag(tag: string): boolean {
  return /^fixture([:\-_\s].*)?$/i.test(tag.trim());
}

/** The tags a person manages: bookkeeping tags are left out. */
export function visibleTags(tags: readonly string[] | null | undefined): string[] {
  return (tags ?? []).filter((tag) => !isFixtureTag(tag));
}

/**
 * A search score for display: the raw number with three significant digits in the tenant locale (`0.0328`). The fused (RRF) score of a
 * hybrid search is a small rank score, not a probability, so it is never shown as a percentage.
 */
export function formatRagScore(score: number, locale: string): string {
  if (!Number.isFinite(score)) return '-';
  return new Intl.NumberFormat(locale, { maximumSignificantDigits: 3 }).format(score);
}

/** How long the bar of a result is, 0 to 100, relative to the best result of the same search (the best one is full). */
export function ragScoreBarWidth(score: number, bestScore: number): number {
  if (!Number.isFinite(score) || !Number.isFinite(bestScore) || bestScore <= 0 || score <= 0) return 0;
  return Math.min(100, Math.round((score / bestScore) * 100));
}

/** The file types the single-document upload accepts (the file dialog filters by them as well). */
export const RAG_DOCUMENT_EXTENSIONS = ['.txt', '.md', '.csv', '.json', '.html', '.pdf', '.docx', '.xlsx', '.xls', '.pptx', '.png', '.jpg', '.jpeg'] as const;

/** True when the file name ends with one of the extensions (case-insensitive); an empty list allows every file. */
export function hasAllowedExtension(fileName: string, extensions: readonly string[] | undefined): boolean {
  if (!extensions || extensions.length === 0) return true;
  const lower = fileName.toLowerCase();
  return extensions.some((extension) => lower.endsWith(extension.toLowerCase()));
}
