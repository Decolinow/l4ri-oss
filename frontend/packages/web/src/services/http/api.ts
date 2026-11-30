const runtimeApiUrl =
  typeof window !== 'undefined'
    ? window.__LARI_CONFIG__?.apiUrl
    : undefined;

const configuredApiUrl =
  runtimeApiUrl || process.env.REACT_APP_API_URL || 'https://localhost:7288';

export function getApiBaseUrl(): string {
  return configuredApiUrl.replace(/\/+$/, '');
}

/** @deprecated Prefer getApiBaseUrl() from the public frontend entry. */
export const API_URL = getApiBaseUrl();

export { ApiRequestError, errorCause } from './apiError';
export type { ApiErrorCause, ApiRequestErrorInit } from './apiError';
