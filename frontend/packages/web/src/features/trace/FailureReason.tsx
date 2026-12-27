import React, { useState } from 'react';
import { Button, Typography } from 'antd';
import { t } from '../../i18n';

/** Longer than this a reason may not fit in two lines of the state column. */
const FOLD_FROM = 70;

/** Why a run failed: two lines, and the whole of it on request. */
export function FailureReason({ reason }: { reason: string }) {
  const [open, setOpen] = useState(false);
  return (
    <span className="run-history-reason">
      <Typography.Text type="danger" className={open ? undefined : 'run-history-reason__text'}>{reason}</Typography.Text>
      {reason.length > FOLD_FROM && (
        <Button type="link" size="small" className="run-history-inline-link" aria-expanded={open}
          onClick={(event) => { event.stopPropagation(); setOpen((value) => !value); }}
          onKeyDown={(event) => event.stopPropagation()}>
          {open ? t('See less') : t('See more')}
        </Button>
      )}
    </span>
  );
}
