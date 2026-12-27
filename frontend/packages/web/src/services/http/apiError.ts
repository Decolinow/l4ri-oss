import { t } from '../../i18n';
/** Why a request failed, in terms a user can act on. */
export type ApiErrorCause =
  | 'authentication-required'
  | 'module-disabled'
  | 'permission-denied'
  | 'not-found'
  | 'conflict'
  | 'unavailable'
  | 'unknown';

export interface ApiRequestErrorInit {
  /** HTTP status, or 0 when no response was received (network failure, timeout). */
  status: number;
  /** Machine-readable problem code, when the server sent one. */
  code?: string;
  /** Problem `detail` (or `message`) text from the response body. */
  detail?: string;
  /** Correlation id from the response body or a supported trace/correlation response header. */
  traceId?: string;
  /** Seconds the server asked the caller to wait before retrying. */
  retryAfterSeconds?: number;
  /** Name of the disabled module, when the server rejected the call because a module is off. */
  moduleName?: string;
  /** What the server said is wrong, one line per problem (`field: message`), from the problem body's `errors`. */
  fieldErrors?: readonly string[];
}

/**
 * Error thrown by the shared request hook for a failed call. `message` keeps
 * the text callers already display; the other fields let screens choose a
 * cause-specific state through `errorCause`.
 */
export class ApiRequestError extends Error {
  readonly status: number;
  readonly code?: string;
  readonly detail?: string;
  readonly traceId?: string;
  readonly retryAfterSeconds?: number;
  readonly moduleName?: string;
  readonly fieldErrors?: readonly string[];

  constructor(message: string, init: ApiRequestErrorInit) {
    super(message);
    this.name = 'ApiRequestError';
    this.status = init.status;
    this.code = init.code;
    this.detail = init.detail;
    this.traceId = init.traceId;
    this.retryAfterSeconds = init.retryAfterSeconds;
    this.moduleName = init.moduleName;
    this.fieldErrors = init.fieldErrors;
  }
}

/** Puts the text a server wrote for people into the words the host shows. */
export type ErrorTextTranslator = (text: string, status: number) => string;

let translator: ErrorTextTranslator | undefined;

/**
 * Registers the host's translator of server error texts. The shared request hook applies it to the message, the detail
 * and the field errors it throws, so the screens of this package need no translation of their own. Codes are not changed.
 */
export function setErrorTextTranslator(next: ErrorTextTranslator | undefined): void {
  translator = next;
}

export function translateErrorText(text: string, status: number): string {
  return translator ? translator(text, status) : text;
}

const MODULE_CODE = /module[\s_-]*(not[\s_-]*enabled|disabled)/i;

function causeFromStatus(status: number): ApiErrorCause {
  if (status === 401) return 'authentication-required';
  if (status === 403) return 'permission-denied';
  if (status === 404) return 'not-found';
  if (status === 409) return 'conflict';
  if (status === 0 || status === 408 || status === 429 || status >= 500) return 'unavailable';
  return 'unknown';
}

/**
 * Maps a failed request to a cause. The backend answers a call to a module
 * that is off for the tenant with 403 and a problem body titled
 * "Module Not Enabled" carrying a `moduleName` extension, so a `moduleName`
 * or a module-disabled `code` wins over the plain status mapping.
 */
export function errorCause(error: unknown): ApiErrorCause {
  if (error instanceof ApiRequestError) {
    if (error.moduleName || (error.code && MODULE_CODE.test(error.code))) {
      return 'module-disabled';
    }
    return causeFromStatus(error.status);
  }
  if (error instanceof TypeError) return 'unavailable';
  if (error && typeof error === 'object' && typeof (error as { status?: unknown }).status === 'number') {
    return causeFromStatus((error as { status: number }).status);
  }
  return 'unknown';
}

/**
 * Text for a banner that has no room for a full state: a network or server
 * failure, a missing permission or a disabled module is described with its
 * cause and a next step instead of the raw transport message. Rate limits,
 * validation messages and other errors keep their own wording.
 */
export function friendlyErrorMessage(error: unknown, fallback: string): string {
  const status = error instanceof ApiRequestError ? error.status : undefined;
  if (status === 429) return error instanceof Error ? error.message : fallback;
  switch (errorCause(error)) {
    case 'authentication-required':
      return t('Sign in to continue. Your session may have expired.');
    case 'module-disabled':
      return t('This module is not enabled for this workspace. Ask an administrator to enable it.');
    case 'permission-denied':
      return t('You do not have access to do this. Ask an administrator for access.');
    case 'unavailable':
      return status === undefined || status === 0
        ? t('Could not reach the service. Check that it is running and try again.')
        : t('The service is unavailable. Check that it is running and try again.');
    default:
      return error instanceof Error && error.message ? error.message : fallback;
  }
}
