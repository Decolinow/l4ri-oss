import React from 'react';
import { Button, Popover, Typography } from 'antd';
import './accessProfiles.css';
import { t } from '../../i18n';

/**
 * A read-only line "Effective permissions: N" with a popover that lists them by label. The list is what the person's
 * profiles allow together (plus any host-level grant); it is never edited here, a profile is.
 */
export function EffectivePermissions({
  permissions,
  labelFor,
}: {
  permissions: readonly string[];
  labelFor: (id: string) => string;
}) {
  const labels = Array.from(new Set(permissions.map(labelFor))).sort((left, right) => left.localeCompare(right));
  return (
    <div className="lari-access-effective">
      <Typography.Text>{t('Effective permissions: {count}', { count: labels.length })}</Typography.Text>
      {labels.length > 0 ? (
        <Popover
          trigger="click"
          placement="bottomLeft"
          title={t('Effective permissions')}
          content={(
            <ul className="lari-access-effective__list">
              {labels.map((label) => <li key={label}>{label}</li>)}
            </ul>
          )}
        >
          <Button type="link" size="small" aria-haspopup="dialog">{t('Show list')}</Button>
        </Popover>
      ) : null}
    </div>
  );
}
