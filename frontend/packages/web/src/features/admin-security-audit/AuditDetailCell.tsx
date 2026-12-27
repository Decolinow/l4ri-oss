import React from 'react';
import { describeUser, type UserLabelSource } from '../../utils/userLabels';
import { LariClampedText } from '../../design-system/components/LariClampedText';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { AUDIT_DETAIL_MAX_FIELDS, describeAuditDetail, isMachineId, plainAuditSentence, shortenIdsInText } from './auditDetail';
import { t } from '../../i18n';

/** A dotted name (a permission such as `acme.reports.production.review`) with a line break offered after each dot. */
function breakAfterDots(value: string): React.ReactNode {
  const parts = value.split('.');
  if (parts.length < 2) return value;
  return parts.map((part, index) => (
    <React.Fragment key={index}>
      {index < parts.length - 1 ? `${part}.` : part}
      {index < parts.length - 1 ? <wbr /> : null}
    </React.Fragment>
  ));
}

/**
 * The Detail cell: a sentence is clamped to three lines with the whole text in a tooltip; a structured payload is a short list of
 * label and value rows and its raw text sits under "Raw payload" (closed), so the table never prints JSON.
 */
export function AuditDetailCell({ detail, users, permissionName }: {
  detail: string | null | undefined;
  users?: readonly UserLabelSource[] | null;
  /** The access catalogue's name for a module's permission id; the id stays in the raw payload. */
  permissionName?: (id: string) => string | undefined;
}) {
  const view = describeAuditDetail(detail, permissionName);
  if (view.kind === 'empty') return <>—</>;
  if (view.kind === 'text') {
    // The tooltip keeps the whole sentence, ids included; the cell names tools in words and cuts any id left in the middle.
    const shortened = shortenIdsInText(plainAuditSentence(t(view.text)));
    return <LariClampedText text={view.text} lines={3} maxWidth={340}>{shortened === view.text ? undefined : shortened}</LariClampedText>;
  }
  // An id says nothing to a person: a user id reads as the name, any other id stays in the raw payload only.
  const readable = view.fields.flatMap((field) => {
    if (!isMachineId(field.value)) return [field];
    const person = describeUser(field.value, users);
    return person.known && !isMachineId(person.text) ? [{ ...field, value: person.text }] : [];
  });
  const shown = readable.slice(0, AUDIT_DETAIL_MAX_FIELDS);
  const hidden = view.fields.length - shown.length;
  return (
    <div className="audit-detail" data-testid="audit-detail-fields">
      <dl className="audit-detail__fields">
        {shown.map((field) => (
          <div className="audit-detail__row" key={field.label}>
            <dt>{field.label}</dt>
            <dd>{breakAfterDots(field.value)}</dd>
          </div>
        ))}
      </dl>
      {hidden > 0 ? <span className="audit-detail__more">{t('+{count} more in the raw payload', { count: hidden })}</span> : null}
      <LariTechnicalDetails summary={t('Raw payload')}><pre className="audit-detail__raw">{view.raw}</pre></LariTechnicalDetails>
    </div>
  );
}
