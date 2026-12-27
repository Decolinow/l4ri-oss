import React from 'react';
import { LariFormSelect as FormSelect } from '../../design-system/components';
import { t } from '../../i18n';

/**
 * Names of headers and environment variables that carry a credential. Mirrors the server's detection so the form warns
 * about the same values the server masks and moves into secrets.
 */
const SENSITIVE_HEADER_NAME = /^(?:.*[-_])?(?:authorization|api-?key|key|token|secret|password|passwd|bearer|cookie|credentials?)$/i;
const NOT_CREDENTIAL_HEADERS = /^(?:x-)?idempotency-key$|^cache-key$|^x-request-key$|^sort-key$|^x-correlation-key$/i;

export function isCredentialHeaderName(name: string): boolean {
  const trimmed = name.trim();
  return trimmed !== '' && !NOT_CREDENTIAL_HEADERS.test(trimmed) && SENSITIVE_HEADER_NAME.test(trimmed);
}

/** A credential-like header whose value is neither a secret reference nor a template. */
export function isRawCredentialHeader(name: string, value: string): boolean {
  return isCredentialHeaderName(name) && value.trim() !== '' && !value.includes('{{');
}

/** Same rule for environment variable names such as GITHUB_TOKEN or DB_PASSWORD. */
export function isCredentialVariableName(name: string): boolean {
  return /^(?:.*_)?(?:API_?KEY|KEY|TOKEN|SECRET|PASSWORD|PASSWD|PASSPHRASE|CREDENTIALS?|AUTHORIZATION)$/i.test(name.trim());
}

/**
 * Select of the tenant's secret keys. The value of a secret is never loaded: the list holds key names only. A key that is
 * stored but no longer listed stays selectable so an edit does not silently drop it.
 */
export function SecretKeySelect({
  label,
  value,
  secretKeys,
  onChange,
  allowEmpty = false,
}: {
  label: string;
  value: string;
  secretKeys: string[];
  onChange: (key: string) => void;
  /** Lets the person clear the choice (an optional secret). */
  allowEmpty?: boolean;
}) {
  const options = value && !secretKeys.includes(value) ? [value, ...secretKeys] : secretKeys;
  return (
    <FormSelect
      aria-label={label}
      value={value}
      placeholder={options.length === 0 ? t('No secrets yet') : allowEmpty ? t('No secret') : t('Choose a secret')}
      allowClear={allowEmpty}
      onChange={(event) => onChange(event.target.value)}
    >
      {options.map((key) => (
        <option key={key} value={key}>{secretKeys.includes(key) ? key : t('{key} (not found)', { key })}</option>
      ))}
    </FormSelect>
  );
}

/** Hint under a secret picker, with the path to create the secret. */
export function SecretsHint() {
  return (
    <>
      {t('The value is read when the call is made and never shown here.')}
      {' '}
      <a href="/admin/secrets">{t('Create or change secrets in Secrets')}</a>.
    </>
  );
}
