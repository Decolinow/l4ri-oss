import React from 'react';
import { Alert } from 'antd';
import { useMediaQuery } from '../../hooks/useMediaQuery';
import { t } from '../../i18n';

/** The width of a phone, as the tab strip and the tables read it. */
const PHONE_QUERY = '(max-width: 575px)';

/** On a phone, a technical screen says that long edits are for a computer; reading and simple actions stay. */
export function EditOnComputerNotice() {
  return useMediaQuery(PHONE_QUERY)
    ? <Alert type="info" showIcon title={t('Read and make quick changes here; edit at length on a computer.')} />
    : null;
}
