import { Flex, Tag, Tooltip, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import type { AdminAgent } from '../../types';
import {
  CUSTOMIZED_TAG_LABEL,
  HOST_TAG_LABEL,
  describeHostValue,
  fieldLabel,
  isCustomizedHostAgent,
  isHostAgent,
} from './agentOverrides';
import { t } from '../../i18n';

/**
 * The origin of an agent in the Agents list: a "Defined by the server" tag for an agent the host registers, and a "Customized"
 * tag with a tooltip (the customized fields and what the host gives each) once the tenant has changed it.
 */
export function AgentOverrideBadge({ agent }: { agent: AdminAgent }) {
  if (!isHostAgent(agent)) return null;
  const fields = agent.customizedFields ?? [];
  return (
    <Flex gap={4} wrap className="agent-override-badge">
      <Tag>{t(HOST_TAG_LABEL)}</Tag>
      {isCustomizedHostAgent(agent) && (
        <Tooltip
          title={(
            <div>
              <strong>{t('Customized fields and their server defaults')}</strong>
              {fields.length === 0 ? (
                <div>{t('This agent differs from the server definition.')}</div>
              ) : (
                <ul className="agent-override-badge__fields">
                  {fields.map((field) => (
                    <li key={field}>
                      <Typography.Text>{fieldLabel(field)}</Typography.Text>
                      {t(': server default ')}
                      {describeHostValue(field, agent.hostDefault?.[field])}
                    </li>
                  ))}
                </ul>
              )}
            </div>
          )}
        >
          <LariStatusTag
            status={CUSTOMIZED_TAG_LABEL}
            labels={{ [CUSTOMIZED_TAG_LABEL]: t(CUSTOMIZED_TAG_LABEL) }}
            tone="info"
            tabIndex={0}
            aria-label={`${t(CUSTOMIZED_TAG_LABEL)}: ${fields.map(fieldLabel).join(', ')}`}
          />
        </Tooltip>
      )}
    </Flex>
  );
}
