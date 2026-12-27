import React from 'react';
import { Typography } from 'antd';
import { t } from '../../i18n';
import { humanizeLabel } from '../tool-arguments/toolArguments';
import type { ApprovalChange } from '../../types/chat';
import './approval-changes.css';

/** The message that originated a call, as the person wrote it. */
export function ApprovalRequest({ request, missingAccess }: { request?: string | null; missingAccess?: boolean }) {
  // Without access the request is withheld, which is not the same as there being none.
  if (missingAccess && !request) return null;
  return (
    <Typography.Paragraph className="lari-approval-request">
      <strong>{t('Request')}:</strong> {request || t('No request recorded.')}
    </Typography.Paragraph>
  );
}

/** What approving changes in the stored record; nothing when the server read no record for the call. */
export function ApprovalChanges({ changes }: { changes?: readonly ApprovalChange[] | null }) {
  if (!changes?.length) return null;
  const value = (text?: string | null) => (text ? text : t('(empty)'));
  return (
    <table className="lari-approval-changes">
      <caption>{t('What changes')}</caption>
      <thead>
        <tr><th scope="col">{t('Field')}</th><th scope="col">{t('Before')}</th><th scope="col">{t('After')}</th></tr>
      </thead>
      <tbody>
        {changes.map((change) => (
          <tr key={change.field}>
            <th scope="row">{humanizeLabel(change.field)}</th>
            <td>{value(change.before)}</td>
            <td>{value(change.after)}</td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}
