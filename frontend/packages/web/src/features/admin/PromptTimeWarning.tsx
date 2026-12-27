import React from 'react';
import { Alert } from 'antd';
import { t } from '../../i18n';

// `date` and `timeHour` stay the same for a while; these two differ on every call.
const VOLATILE_TIME = /\$\{\{\s*(time|utcNow)\s*\}\}/i;

export function usesVolatileTime(prompt: string): boolean {
  return VOLATILE_TIME.test(prompt);
}

/** A warning, which never blocks saving, for a prompt whose time placeholder defeats the provider's prompt cache. */
export function PromptTimeWarning({ prompt }: { prompt: string }) {
  if (!usesVolatileTime(prompt)) return null;
  return (
    <Alert
      type="warning"
      showIcon
      message={t("${{time}} and ${{utcNow}} change on every call, so the provider cannot reuse its prompt cache. Use ${{date}} or ${{timeHour}} instead.")}
    />
  );
}
