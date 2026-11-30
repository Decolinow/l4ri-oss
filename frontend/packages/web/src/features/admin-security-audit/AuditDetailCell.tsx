import React from 'react';
import { LariClampedText } from '../../design-system/components/LariClampedText';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import { AUDIT_DETAIL_MAX_FIELDS, describeAuditDetail } from './auditDetail';

/**
 * The Detail cell: a sentence is clamped to three lines with the whole text in a tooltip; a structured payload is a short list of
 * label and value rows and its raw text sits under "Raw payload" (closed), so the table never prints JSON.
 */
export function AuditDetailCell({ detail }: { detail: string | null | undefined }) {
  const view = describeAuditDetail(detail);
  if (view.kind === 'empty') return <>—</>;
  if (view.kind === 'text') return <LariClampedText text={view.text} lines={3} maxWidth={340} />;
  const shown = view.fields.slice(0, AUDIT_DETAIL_MAX_FIELDS);
  const hidden = view.fields.length - shown.length;
  return (
    <div className="audit-detail" data-testid="audit-detail-fields">
      <dl className="audit-detail__fields">
        {shown.map((field) => (
          <div className="audit-detail__row" key={field.label}>
            <dt>{field.label}</dt>
            <dd>{field.value}</dd>
          </div>
        ))}
      </dl>
      {hidden > 0 ? <span className="audit-detail__more">+{hidden} more in the raw payload</span> : null}
      <LariTechnicalDetails summary="Raw payload"><pre className="audit-detail__raw">{view.raw}</pre></LariTechnicalDetails>
    </div>
  );
}
