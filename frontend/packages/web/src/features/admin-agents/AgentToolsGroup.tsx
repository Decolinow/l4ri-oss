import { toolDisplay } from '../../utils/toolName';
import React from 'react';
import { LariFormSection as FormSection } from '../../design-system/components/LariForm';
import { LariMultiSelect as MultiSelect } from '../../design-system/components';
import { AdminSkill, AdminTool, ModuleStatus } from '../../types';
import { toggleValue } from '../admin/accessControl';
import { AgentChoiceField } from './AgentChoiceField';
import { type AgentDraft } from './agentDraft';
import { Tag, Tooltip, Typography } from 'antd';
import { AgentEditorGroup } from './AgentEditorDialog';
import { t, tn } from '../../i18n';
import { groupToolsByModule } from './agentToolGroups';
import type { ReactNode } from 'react';
import type { Dispatch, SetStateAction } from 'react';

/** The tools and skills the agent may use. */
export function AgentToolsGroup({
  agentDraft,
  setAgentDraft,
  tools,
  modules,
  skills,
  permissionName,
  hidden,
  hooks,
}: {
  agentDraft: AgentDraft;
  setAgentDraft: Dispatch<SetStateAction<AgentDraft>>;
  tools: AdminTool[];
  modules: ModuleStatus[];
  skills: AdminSkill[];
  permissionName: (permission: string) => string;
  hidden: boolean;
  hooks: ReactNode;
}) {
  const toolModuleGroups = groupToolsByModule(tools, modules);

  return (
    <AgentEditorGroup id="agent-editor-tools" title={t('Tools and skills')} hidden={hidden}>
      <FormSection title={t('Tools')} description={t('The tools this agent may call, grouped by the module that provides them.')}>
        {toolModuleGroups.length === 0 ? (
          <p className="agent-editor__empty">{t('No tools are available for this organization.')}</p>
        ) : (
          toolModuleGroups.map((group) => (
            <div key={group.key} className="agent-tool-group" role="group" aria-label={group.label}>
              <div className="agent-tool-group__header">
                <Typography.Text strong>{group.label}</Typography.Text>
                <span className="agent-tool-group__count">
                  {tn(group.tools.length, '{count} available tool', '{count} available tools')}
                </span>
              </div>
              <div className="agent-tool-group__permissions">
                <span>{t('Needs permission')}</span>
                {group.permissions.length > 0 ? (
                  group.permissions.map((permission) => (
                    <Tooltip key={permission} title={permission}>
                      <Tag>{permissionName(permission)}</Tag>
                    </Tooltip>
                  ))
                ) : (
                  <span>{t('none beyond the basics')}</span>
                )}
              </div>
              <AgentChoiceField
                label={t('Tools')}
                ariaLabel={t('{module} tools', { module: group.label })}
                placeholder={t('Select allowed tools')}
                values={group.tools.map((tool) => tool.name)}
                labels={Object.fromEntries(
                  group.tools.map((tool) => [tool.name, toolDisplay(tool.name).isFriendly ? toolDisplay(tool.name).label : tool.displayName || tool.name])
                )}
                selected={agentDraft.toolNames}
                onChange={(value, checked) =>
                  setAgentDraft({
                    ...agentDraft,
                    toolNames: toggleValue(agentDraft.toolNames, value, checked),
                  })
                }
              />
            </div>
          ))
        )}
      </FormSection>

      <FormSection
        title={t('Skills')}
        description={t('Agents can search and read only the skills selected here. Reading a skill exposes its declared tools for the current run.')}
      >
        {skills.length === 0 ? (
          <p className="agent-editor__empty">{t('No skills are available for this organization.')}</p>
        ) : (
          <MultiSelect
            aria-label={t('Skills')}
            placeholder={t('Select skills')}
            searchPlaceholder={t('Search skills')}
            options={skills
              .filter((skill) => skill.isEnabled)
              .map((skill) => ({
                value: skill.key,
                label: t(skill.displayName || skill.key),
                searchText: `${skill.key} ${skill.description} ${t(skill.description)}`,
              }))}
            value={agentDraft.skillBindings
              .filter(
                (binding) =>
                  binding.isEnabled &&
                  skills.some(
                    (skill) =>
                      skill.isEnabled &&
                      skill.key.toLowerCase() === binding.skillKey.toLowerCase()
                  )
              )
              .map((binding) => binding.skillKey)}
            onChange={(skillKeys) =>
              setAgentDraft((current) => {
                const enabledSkillKeys = new Set(
                  skills
                    .filter((skill) => skill.isEnabled)
                    .map((skill) => skill.key.toLowerCase())
                );
                const retained = current.skillBindings.filter(
                  (binding) => !enabledSkillKeys.has(binding.skillKey.toLowerCase())
                );
                const selected = skills
                  .filter(
                    (skill) =>
                      skill.isEnabled &&
                      skillKeys.some(
                        (key) => key.toLowerCase() === skill.key.toLowerCase()
                      )
                  )
                  .map(
                    (skill) =>
                      current.skillBindings.find(
                        (binding) =>
                          binding.skillKey.toLowerCase() === skill.key.toLowerCase()
                      ) || {
                        skillKey: skill.key,
                        isEnabled: true,
                        toolOverride: null,
                      }
                  );
                return {
                  ...current,
                  skillBindings: [...retained, ...selected],
                };
              })
            }
          />
        )}
      </FormSection>

      {hooks}
    </AgentEditorGroup>
  );
}
