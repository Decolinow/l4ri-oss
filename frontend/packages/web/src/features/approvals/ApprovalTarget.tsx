import React from 'react';
import { t } from '../../i18n';
import type { ApprovalPreview } from './approvalsApi';

/** True for a call that must not be approved unless the screen shows what it acts on. */
export function hidesItsTarget(toolName: string, preview?: ApprovalPreview | null): boolean {
  return toolName === 'delete_memory' && !preview?.lines?.length;
}

/** Argument names that point at a record a person cannot read from the call; a brand and a retry key name nothing to decide on. */
const OPAQUE_ID = /(?<!brand)ids?$/i;
/** Arguments that say in words what the call is about. */
const NAMING = /^(name|title|subject|text|prompt|message|body|query|description|fullName)$/i;

/**
 * True when nothing says what the call acts on: the server could not show its preview, or it has none and the call names its
 * target only by id. Such a call is opened before it can be approved.
 */
export function approvalIsBlind(call: {
  arguments?: unknown; argumentsSummary?: string | null; preview?: ApprovalPreview | null; previewUnavailable?: boolean; changes?: readonly unknown[] | null;
}): boolean {
  if (call.previewUnavailable) return true;
  if (call.preview || call.changes?.length) return false;
  let values: unknown = call.arguments;
  if (typeof values === 'string') {
    try { values = JSON.parse(values); } catch { values = null; }
  }
  const keys = values && typeof values === 'object'
    ? Object.keys(values)
    : Array.from((call.argumentsSummary ?? '').matchAll(/(?:^|,\s+)([A-Za-z]\w*)=/g), (match) => match[1]);
  return keys.some((key) => OPAQUE_ID.test(key) && key !== 'memoryId') && !keys.some((key) => NAMING.test(key));
}

/** Says that no preview exists, where the whole request is shown or is about to be. */
export function NoPreview() {
  return <p className="approval__error" role="alert">{t('No preview is available for this request. Check what it names before approving.')}</p>;
}

/** What the server read from its own records about what a call acts on; a memory deletion without it says so. */
export function ApprovalTarget({ toolName, preview }: { toolName: string; preview?: ApprovalPreview | null }) {
  const lines = preview?.lines ?? [];
  if (toolName === 'delete_memory' && lines.length === 0) {
    return <p className="approval__error" role="alert">{t('The text of this memory cannot be shown here. Only the person who asked can see it, so it cannot be approved without it.')}</p>;
  }
  if (preview?.missing) return <p className="approval__error" role="alert">{t('What this request names no longer exists.')}</p>;
  if (!preview?.subject && lines.length === 0) return null;
  return (
    <div className="approval__hint">
      <strong>{toolName === 'delete_memory' ? t('What will be forgotten') : t('What it acts on')}</strong>
      {preview?.subject && <div>{preview.subject}</div>}
      {lines.length > 0 && <blockquote>{lines.map((line, index) => <div key={index}>{line}</div>)}</blockquote>}
    </div>
  );
}
