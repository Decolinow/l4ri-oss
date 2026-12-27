import React, { useId } from 'react';
import { Flex, Switch } from 'antd';
import { t } from '../../i18n';
import { useShowTests } from '../../utils/showTests';
import { isTestName } from '../../utils/testData';

/**
 * Keeps samples and test records out of a settings list until the person asks for them, with the one choice every list shares.
 * `testSwitch` is nothing when there is nothing to hide.
 */
export function useTestRows<T>(items: readonly T[], names: (item: T) => (string | null | undefined)[], isTest = isTestName) {
  const [showTests, setShowTests] = useShowTests();
  const id = useId();
  const real = items.filter((item) => !isTest(...names(item)));
  const testCount = items.length - real.length;
  return {
    visible: showTests ? [...items] : real,
    testSwitch: testCount === 0 ? null : (
      <Flex gap="small" align="center">
        <Switch id={id} size="small" checked={showTests} onChange={(checked) => setShowTests(checked)} />
        <label htmlFor={id}>{t('Show tests ({count})', { count: testCount })}</label>
      </Flex>
    ),
  };
}
