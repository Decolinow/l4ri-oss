import React from 'react';
import { LariStatusTag } from './LariStatusTag';
import type { LariStatusTone } from '../../utils/labels';
import { msg } from '../../i18n';

/**
 * The one status vocabulary of the content and review screens a host builds on this package: a value has the same tone and the same
 * words wherever it appears, so "Approved" is never blue on one screen and green on another. A screen that needs plainer
 * wording for its own subject passes `labels`; the tone never changes per screen.
 */
export const STATUS_TONES: Readonly<Record<string, LariStatusTone>> = {
  // Success: finished well, or in force.
  Active: 'success',
  Approved: 'success',
  Accepted: 'success',
  Briefed: 'success',
  Completed: 'success',
  Connected: 'success',
  Eligible: 'success',
  Linked: 'success',
  Live: 'success',
  Measured: 'success',
  Pass: 'success',
  Public: 'success',
  Published: 'success',
  Succeeded: 'success',
  Suggested: 'success',
  Valid: 'success',
  Verified: 'success',
  // In progress or waiting for something to happen by itself.
  Deferred: 'info',
  InProduction: 'info',
  New: 'info',
  Pending: 'info',
  PendingReview: 'info',
  Planned: 'info',
  Claimed: 'info',
  Uploading: 'info',
  PrivateOnly: 'info',
  Proposed: 'info',
  Researching: 'info',
  Running: 'info',
  Scheduled: 'info',
  // Needs a person or has a caveat. Stale (transient, clears by itself) stays here; Expired (a credential that needs action) is below.
  Ambiguous: 'warning',
  NotFound: 'warning',
  OutcomeUnknown: 'warning',
  Warning: 'warning',
  InReview: 'warning',
  NeedsEvidence: 'warning',
  OffBrand: 'warning',
  PendingApproval: 'warning',
  Paused: 'warning',
  Retryable: 'warning',
  Sandbox: 'warning',
  Stale: 'warning',
  Suspended: 'warning',
  WaitingReview: 'warning',
  Erasing: 'warning',
  // Stopped or refused.
  Blocking: 'error',
  Blocked: 'error',
  Expired: 'error',
  CommercialBlocked: 'error',
  Failed: 'error',
  RefreshFailed: 'error',
  Rejected: 'error',
  Revoked: 'error',
  circuit_open: 'error',
  // Nothing to act on.
  Archived: 'neutral',
  Cancelled: 'neutral',
  Dismissed: 'neutral',
  Draft: 'neutral',
  Duplicate: 'neutral',
  Erased: 'neutral',
  Idea: 'neutral',
  NotUnknown: 'neutral',
  NotConfigured: 'neutral',
  Ready: 'neutral',
  Retired: 'neutral',
  Skipped: 'neutral',
  Snoozed: 'neutral',
  Unchanged: 'neutral',
};

/** Words that read better than the humanised value, for every screen. */
export const STATUS_LABELS: Readonly<Record<string, string>> = {
  PendingApproval: msg('Waiting for approval'),
  WaitingReview: msg('Waiting for review'),
  OutcomeUnknown: msg('Outcome unknown'),
  RefreshFailed: msg('Refresh failed'),
  NotFound: msg('Not found'),
  NotUnknown: msg('Not unknown'),
};

/** Whether the registry knows the value; a test walks every enum the screens show and fails on an unknown one. */
export function isKnownStatus(value: string): boolean {
  return Object.prototype.hasOwnProperty.call(STATUS_TONES, value);
}

export interface StatusTagProps {
  status: string;
  /** Wording for this screen only, for example "Not reviewed" for a facial output that is pending. */
  labels?: Readonly<Record<string, string>>;
  testId?: string;
}

/** A status as a tag that carries words, never colour alone. */
export function StatusTag({ status, labels, testId }: StatusTagProps) {
  const tag = <LariStatusTag status={status} toneMap={STATUS_TONES} labels={labels ? { ...STATUS_LABELS, ...labels } : STATUS_LABELS} />;
  return testId ? <span data-testid={testId}>{tag}</span> : tag;
}
