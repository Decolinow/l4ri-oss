import React from 'react';
import { Flex, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { t, tn } from '../../i18n';
import { plainToolLabel } from '../../utils/toolName';
import type { Plan } from './plansApi';

const DESTRUCTIVE = /(^|_)(delete|remove|purge|erase|drop|revoke|destroy|cancel)(_|$)/i;

/**
 * What the plan may change. Shown first are the tools the tasks ask for by name; the rest of what the agents are allowed stays one
 * click away, and the line that opens it says how much of it deletes.
 */
export function PlanWriteTools({ plan }: { plan: Plan }) {
  // One task whose tools cannot be listed makes "none" untrue.
  const reported = !plan.tasks.some((task) => task.writeTools === null)
    && (plan.writeTools !== undefined || plan.tasks.some((task) => task.writeTools !== undefined));
  const all = [...new Set([...(plan.writeTools ?? []), ...plan.tasks.flatMap((task) => task.writeTools ?? [])])];
  const asked = new Set(plan.tasks.flatMap((task) => (task.doneWhen ?? []).map((check) => check.toolName)));
  const used = all.filter((name) => asked.has(name));
  const rest = all.filter((name) => !asked.has(name));
  const destructive = rest.filter((name) => DESTRUCTIVE.test(name)).length;
  const tags = (names: string[]) => (
    <Flex gap={4} wrap>
      {names.map((name) => <LariStatusTag key={name} status={name} labels={{ [name]: plainToolLabel(name) }} tone={DESTRUCTIVE.test(name) ? 'error' : 'neutral'} />)}
    </Flex>
  );
  return (
    <Flex vertical gap="small" data-testid="plan-write-tools">
      <Typography.Text strong>{t('What the assigned agents may change')}</Typography.Text>
      {used.length > 0 && tags(used)}
      {all.length > 0 && used.length === 0 && <Typography.Text>{t('No task asks for a change by name.')}</Typography.Text>}
      {rest.length > 0 && (
        <details>
          <summary>
            {tn(rest.length, 'View {count} more permission', 'View {count} more permissions')}
            {destructive > 0 && (
              <Typography.Text type="danger"> · {tn(destructive, '{count} of them deletes', '{count} of them delete')}</Typography.Text>
            )}
          </summary>
          <Typography.Paragraph type="secondary">{t('Everything these agents are allowed to change, even where no task asks for it.')}</Typography.Paragraph>
          {tags(rest)}
        </details>
      )}
      {all.length === 0 && reported && <Typography.Text>{t('None')}</Typography.Text>}
      {!reported && <Typography.Text type="warning">{t('Not fully listed. This plan may write.')}</Typography.Text>}
    </Flex>
  );
}
