import { toolRiskDescription } from '../../utils/labels';
import React, { useMemo, useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  LariFormInput as FormInput,
  LariFormNumber as FormNumber,
  LariFormSection,
  LariFormTextarea as FormTextarea,
  LariFormToggleField as FormToggleField,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariCodeBlock } from '../../design-system/components/LariCodeBlock';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { IntegrationSection } from './IntegrationSection';
import { useAuth } from '../../app/AuthContext';
import { useRegisteredAdminPermissionGroups } from '../../app/frontend/frontendHostContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useLariConfirm } from '../../design-system/hooks';
import {
  LariDataTable as EntityTable,
  LariEmptyState as EmptyState,
  LariFormCheckbox as FormCheckbox,
  LariFormSelect as FormSelect,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariRepeatableFieldList,
} from '../../design-system/components';
import {
  API_TOOL_AUTHENTICATION_OPTIONS,
  ApiTool,
  ApiToolAuthenticationType,
  ApiToolParameter,
  INTEGRATION_TOOL_RISK_OPTIONS,
  IntegrationToolRisk,
  TOOL_EXECUTION_MODE_HINT,
  TOOL_EXECUTION_MODE_OPTIONS,
  ToolExecutionMode,
} from '../../types';
import { LariAlert } from '../../design-system/components/LariAlert';
import {
  isCredentialHeaderName,
  isRawCredentialHeader,
  SecretKeySelect,
  SecretsHint,
} from './secretReferences';
import { getAdminPermissionIds, permissionLabel, ROLES } from '../admin/accessControl';
import { Button, Input } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { msg, t } from '../../i18n';
import {
  ExperimentOutlined as FlaskConical, LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2 } from '@ant-design/icons';
import { useTestRows } from '../admin/useTestRows';

const emptyAuthentication = {
  type: 'None' as ApiToolAuthenticationType,
  secretKey: '',
  headerName: '',
  username: '',
};

const emptyParameter: ApiToolParameter = {
  name: '',
  description: '',
  type: 'string',
  isRequired: true,
  defaultValue: null,
};

const emptyApiDraft = {
  name: '',
  description: '',
  httpMethod: 'POST',
  endpointTemplate: '',
  bodyTemplate: '{\n  "value": "{{value}}"\n}',
  contentType: 'application/json',
  headers: [] as Array<{ key: string; value: string }>,
  authentication: emptyAuthentication,
  parameters: [{ ...emptyParameter, name: 'value' }] as ApiToolParameter[],
  isEnabled: true,
  risk: 'Privileged' as IntegrationToolRisk,
  requiresApproval: true,
  requiredRoles: [] as string[],
  requiredPermissions: ['lari.tools.execute'],
  timeoutSeconds: 30,
  annotation: '',
  executionMode: 'Inline' as ToolExecutionMode,
};

export const ACTIVITY_LABEL_MAX_LENGTH = 200;
export const NO_PERMISSION_HINT =
  msg('No permission required: everyone who can use an agent with this tool can call it, including chat-only users.');
export const ACTIVITY_LABEL_HINT =
  msg('Shown in the chat while the tool runs, for example "Looking up order ${orderId}". Use ${parameter} to insert an argument. Leave empty to show "Using <tool name>".');

export function ApiToolsPanel({
  apiTools,
  secretKeys = [],
  onReload,
  onNotice,
  onError,
}: {
  apiTools: ApiTool[];
  /** Keys of the tenant's secrets (names only), offered as credential references. */
  secretKeys?: string[];
  onReload: () => Promise<void>;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const adminPermissionGroups = useRegisteredAdminPermissionGroups();
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const [editingApi, setEditingApi] = useState<ApiTool | null>(null);
  const [apiDraft, setApiDraft] = useState(emptyApiDraft);
  const [testArguments, setTestArguments] = useState('{\n  "value": "example"\n}');
  const [testResult, setTestResult] = useState('');
  const [isSaving, setIsSaving] = useState(false);
  const [showEditor, setShowEditor] = useState(false);
  const permissionOptions = getAdminPermissionIds(adminPermissionGroups, apiDraft.requiredPermissions);

  const beginApi = (tool?: ApiTool) => {
    setEditingApi(tool || null);
    setApiDraft(tool
      ? {
          name: tool.name,
          description: tool.description,
          httpMethod: tool.httpMethod,
          endpointTemplate: tool.endpointTemplate,
          bodyTemplate: tool.bodyTemplate || '',
          contentType: tool.contentType,
          headers: Object.entries(tool.headers).map(([key, value]) => ({ key, value })),
          authentication: {
            type: tool.authentication?.type ?? 'None',
            secretKey: tool.authentication?.secretKey ?? '',
            headerName: tool.authentication?.headerName ?? '',
            username: tool.authentication?.username ?? '',
          },
          parameters: tool.parameters,
          isEnabled: tool.isEnabled,
          risk: tool.risk,
          requiresApproval: tool.requiresApproval,
          requiredRoles: tool.requiredRoles,
          requiredPermissions: tool.requiredPermissions,
          timeoutSeconds: tool.timeoutSeconds,
          annotation: tool.annotation ?? '',
          executionMode: tool.executionMode ?? 'Inline',
        }
      : emptyApiDraft);
    setTestResult('');
    setShowEditor(true);
  };

  const closeEditor = () => setShowEditor(false);

  const saveApi = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editingApi
          ? `/api/admin/integrations/api-tools/${editingApi.id}`
          : '/api/admin/integrations/api-tools',
        {
          method: editingApi ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            ...apiDraft,
            headers: Object.fromEntries(apiDraft.headers
              .filter((header) => header.key.trim() && header.value.trim())
              .map((header) => [header.key.trim(), header.value])),
            // Always sent, so that choosing "None" clears a stored credential. Only a secret key is sent, never a value.
            authentication: apiDraft.authentication.type === 'None'
              ? { type: 'None' }
              : {
                  type: apiDraft.authentication.type,
                  secretKey: apiDraft.authentication.secretKey,
                  headerName: apiDraft.authentication.type === 'ApiKey'
                    ? apiDraft.authentication.headerName.trim()
                    : null,
                  username: apiDraft.authentication.type === 'Basic'
                    ? apiDraft.authentication.username.trim()
                    : null,
                },
            bodyTemplate: apiDraft.httpMethod === 'GET'
              || apiDraft.httpMethod === 'HEAD'
              ? null
              : apiDraft.bodyTemplate || null,
          }),
        }
      ) as ApiTool;
      await onReload();
      beginApi(saved);
      onNotice(t('Tool {name} published as {exposedName}.', { name: saved.name, exposedName: saved.exposedName }));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to save tool.'));
    } finally {
      setIsSaving(false);
    }
  };

  const deleteApi = async (tool: ApiTool) => {
    if (!(await confirm(t('Delete the tool {name}?', { name: tool.name })))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(
        `/api/admin/integrations/api-tools/${tool.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error(t('Could not delete the tool.'));
      await onReload();
      setEditingApi(null);
      closeEditor();
      onNotice(t('API tool deleted.'));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to delete tool.'));
    } finally {
      setIsSaving(false);
    }
  };

  const testApi = async () => {
    if (!editingApi) return;
    setIsSaving(true);
    onError(null);
    setTestResult('');
    try {
      JSON.parse(testArguments);
      const result = await requestJson(
        `/api/admin/integrations/api-tools/${editingApi.id}/test`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ arguments: testArguments }),
        }
      );
      setTestResult(result.response || JSON.stringify(result, null, 2));
    } catch (error) {
      onError(error instanceof Error ? error.message : t('Failed to test tool.'));
    } finally {
      setIsSaving(false);
    }
  };

  // A typed header value that is not a secret reference. A value the server masked (an unmigrated legacy header) counts too.
  const hasRawCredentialHeader = apiDraft.headers.some((header) => isRawCredentialHeader(header.key, header.value));
  const authenticationIncomplete = apiDraft.authentication.type !== 'None'
    && (!apiDraft.authentication.secretKey
      || (apiDraft.authentication.type === 'ApiKey' && !apiDraft.authentication.headerName.trim())
      || (apiDraft.authentication.type === 'Basic' && !apiDraft.authentication.username.trim()));

  const templateParameters = useMemo(
    () => apiDraft.parameters.filter((parameter) => parameter.name.trim()),
    [apiDraft.parameters]
  );

  const toolRows = useTestRows(apiTools, (tool) => [tool.name]);
  return (
    <>
      {toolRows.testSwitch}
      <EntityTable
        newLabel={t('New API tool')}
        onNew={() => beginApi()}
        items={toolRows.visible}
        getKey={(tool) => tool.id}
        onEdit={(tool) => beginApi(tool)}
        onDelete={(tool) => deleteApi(tool)}
        getRowLabel={(tool) => tool.name}
        searchPlaceholder={t('Search API tools…')}
        getSearchText={(tool) => `${tool.name} ${tool.httpMethod} ${tool.endpointTemplate}`}
        emptyState={<EmptyState>{t('Register an endpoint to turn it into a tool.')}</EmptyState>}
        columns={[
          {
            header: t('Tool'),
            render: (tool) => (
              <div className="entity-table__title">
                <span className={`http-method method-${tool.httpMethod.toLowerCase()}`}>
                  {tool.httpMethod}
                </span>
                <div>
                  <strong>{tool.name}</strong>
                  <small>{tool.endpointTemplate}</small>
                </div>
              </div>
            ),
          },
          {
            header: t('Status'),
            render: (tool) => (
              <LariStatusTag status={tool.isEnabled ? 'Enabled' : 'Disabled'} />
            ),
          },
        ]}
      />

      {showEditor && (
        <Modal
          title={editingApi ? t('Edit API tool') : t('New API tool')}
          subtitle={(
            <>
              {t('Use placeholders like {example} in the URL, headers, and body.', { example: '{{customerId}}' })}
              {editingApi?.exposedName
                ? <> {t('Tool id:')} <LariCopyChip value={editingApi.exposedName} label={t('tool id')} /></>
                : <> {t('The tool id is generated when saving.')}</>}
            </>
          )}
          icon={<lariIcons.api aria-hidden className="lari-u-font-size-18px" />}
          onClose={closeEditor}
          wide
          footer={(
            <FormFooter onCancel={closeEditor}
              blockedReason={describeMissingFields([
                !apiDraft.name.trim() && t('Friendly name'),
                !apiDraft.description.trim() && t('Description for the agent'),
                !apiDraft.endpointTemplate.trim() && t('Endpoint template'),
                authenticationIncomplete && t('Authentication secret, header name or user name'),
              ])}
              danger={editingApi ? (
                <Button type="text" danger icon={<Trash2 aria-hidden className="lari-u-font-size-14px" />} onClick={() => deleteApi(editingApi)} aria-label={t('Delete')} title={t('Delete')}>{t('Delete')}</Button>
              ) : undefined}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2 aria-hidden  className="spin lari-u-font-size-15px" /> : <Save aria-hidden className="lari-u-font-size-15px" />}
                onClick={saveApi}
                disabled={isSaving
                  || !apiDraft.name.trim()
                  || !apiDraft.description.trim()
                  || !apiDraft.endpointTemplate.trim()
                  || authenticationIncomplete}
              >
                {t('Save API tool')}
              </Button>
            </FormFooter>
          )}
        >

        <FormGrid columns={2}>
          <FormField label={t('Friendly name')} required>
            <FormInput
              value={apiDraft.name}
              onChange={(event) => setApiDraft({ ...apiDraft, name: event.target.value })}
              placeholder={t('Look up order')}
            />
          </FormField>
          <FormField label={t('Method')}>
            <FormSelect
              aria-label={t('HTTP method')}
              value={apiDraft.httpMethod}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                httpMethod: event.target.value,
              })}
            >
              {['GET', 'POST', 'PUT', 'PATCH', 'DELETE', 'HEAD'].map((method) =>
                <option key={method}>{method}</option>)}
            </FormSelect>
          </FormField>
          <FormField label={t('Description for the agent')} span={2} required>
            <FormInput
              value={apiDraft.description}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                description: event.target.value,
              })}
              placeholder={t('When and why this tool should be used')}
            />
          </FormField>
          <FormField label={t('Endpoint template')} span={2} required>
            <FormInput
              value={apiDraft.endpointTemplate}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                endpointTemplate: event.target.value,
              })}
              placeholder="https://api.example.com/orders/{{orderId}}"
            />
          </FormField>
          <FormField label={t('Activity label')} hint={t(ACTIVITY_LABEL_HINT)}>
            <FormInput
              aria-label={t('Activity label')}
              value={apiDraft.annotation}
              maxLength={ACTIVITY_LABEL_MAX_LENGTH}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                annotation: event.target.value,
              })}
              placeholder={t('Looking up order ${orderId}')}
            />
          </FormField>
          <FormField label={t('Execution')} hint={t(TOOL_EXECUTION_MODE_HINT)}>
            <FormSelect
              aria-label={t('Execution mode')}
              value={apiDraft.executionMode}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                executionMode: event.target.value as ToolExecutionMode,
              })}
            >
              {TOOL_EXECUTION_MODE_OPTIONS.map((option) =>
                <option key={option.value} value={option.value}>{t(option.label)}</option>)}
            </FormSelect>
          </FormField>
        </FormGrid>

        <IntegrationSection icon={<lariIcons.parameters aria-hidden />} title={t('Parameters')} subtitle={t('Contract shown to the model')}>
          <LariRepeatableFieldList
            className="parameter-list lari-tool-rows"
            items={apiDraft.parameters}
            onChange={(parameters) => setApiDraft({ ...apiDraft, parameters })}
            createItem={() => ({ ...emptyParameter })}
            addLabel={t('Parameter')}
            removeLabel={t('Remove parameter')}
            renderItem={(parameter, index, update) => (
              <div className="parameter-row">
                <FormInput
                  aria-label={t('Parameter {number} name', { number: index + 1 })}
                  value={parameter.name}
                  onChange={(event) => update({ name: event.target.value })}
                  placeholder="orderId"
                />
                <FormSelect
                  aria-label={t('Parameter {number} type', { number: index + 1 })}
                  value={parameter.type}
                  onChange={(event) => update({
                    type: event.target.value as ApiToolParameter['type'],
                  })}
                >
                  {['string', 'number', 'integer', 'boolean', 'object', 'array']
                    .map((type) => <option key={type}>{type}</option>)}
                </FormSelect>
                <FormInput
                  className="parameter-description"
                  aria-label={t('Parameter {number} description', { number: index + 1 })}
                  value={parameter.description}
                  onChange={(event) => update({ description: event.target.value })}
                  placeholder={t('Description')}
                />
                <FormInput
                  className="parameter-default"
                  aria-label={t('Parameter {number} default value', { number: index + 1 })}
                  value={parameter.defaultValue ?? ''}
                  onChange={(event) => update({
                    defaultValue: event.target.value === '' ? null : event.target.value,
                  })}
                  placeholder={t('Default (optional)')}
                />
                <FormCheckbox
                    checked={parameter.isRequired}
                    onChange={(event) => update({ isRequired: event.target.checked })}
                >{t('required')}</FormCheckbox>
              </div>
            )}
          />
        </IntegrationSection>

        <IntegrationSection icon={<lariIcons.authentication aria-hidden />} title={t('Authentication')} subtitle={t('The credential is a reference to a secret')}>
          <FormGrid columns={2}>
            <FormField label={t('Authentication type')}>
              <FormSelect
                aria-label={t('Authentication type')}
                value={apiDraft.authentication.type}
                onChange={(event) => setApiDraft({
                  ...apiDraft,
                  authentication: {
                    ...apiDraft.authentication,
                    type: event.target.value as ApiToolAuthenticationType,
                  },
                })}
              >
                {API_TOOL_AUTHENTICATION_OPTIONS.map((option) => (
                  <option key={option.value} value={option.value}>{t(option.label)}</option>
                ))}
              </FormSelect>
            </FormField>
            {apiDraft.authentication.type !== 'None' && (
              <FormField label={t('Secret')} required hint={<SecretsHint />}>
                <SecretKeySelect
                  label={t('Authentication secret')}
                  value={apiDraft.authentication.secretKey}
                  secretKeys={secretKeys}
                  onChange={(secretKey) => setApiDraft({
                    ...apiDraft,
                    authentication: { ...apiDraft.authentication, secretKey },
                  })}
                />
              </FormField>
            )}
            {apiDraft.authentication.type === 'ApiKey' && (
              <FormField label={t('Header name')} required hint={t('The header that carries the key, for example X-Api-Key.')}>
                <FormInput
                  aria-label={t('Authentication header name')}
                  value={apiDraft.authentication.headerName}
                  onChange={(event) => setApiDraft({
                    ...apiDraft,
                    authentication: { ...apiDraft.authentication, headerName: event.target.value },
                  })}
                  placeholder="X-Api-Key"
                />
              </FormField>
            )}
            {apiDraft.authentication.type === 'Basic' && (
              <FormField label={t('User name')} required hint={t('The secret holds the password.')}>
                <FormInput
                  aria-label={t('Authentication user name')}
                  value={apiDraft.authentication.username}
                  onChange={(event) => setApiDraft({
                    ...apiDraft,
                    authentication: { ...apiDraft.authentication, username: event.target.value },
                  })}
                />
              </FormField>
            )}
          </FormGrid>
          {hasRawCredentialHeader && (
            <LariAlert tone="warning">
              {editingApi?.credentialMigrationFailed
                ? t('A header of this tool still holds a credential: it could not be moved to a secret automatically.')
                : t('A header of this tool holds a credential as its value.')}
              {' '}{t('Create a secret, choose it above and remove the header.')}
            </LariAlert>
          )}
        </IntegrationSection>

        <IntegrationSection icon={<lariIcons.headers aria-hidden />} title={t('Headers')} subtitle={t('Fixed values or templates. Credentials belong in Authentication.')}>
          <LariRepeatableFieldList
            className="header-list lari-tool-rows"
            items={apiDraft.headers}
            onChange={(headers) => setApiDraft({ ...apiDraft, headers })}
            createItem={() => ({ key: '', value: '' })}
            addLabel={t('Header')}
            removeLabel={t('Remove header')}
            renderItem={(header, index, update) => (
              <div className="header-row">
              <FormInput
                aria-label={t('Header {number} name', { number: index + 1 })}
                value={header.key}
                onChange={(event) => update({ key: event.target.value })}
                placeholder="X-Correlation-Id"
              />
              {isCredentialHeaderName(header.key) ? (
                <Input.Password
                  aria-label={t('Header {number} value', { number: index + 1 })}
                  className="lari-form-control lari-form-control--full-width"
                  autoComplete="new-password"
                  value={header.value}
                  onChange={(event) => update({ value: event.target.value })}
                  placeholder={t('Secret value')}
                />
              ) : (
                <FormInput
                  aria-label={t('Header {number} value', { number: index + 1 })}
                  value={header.value}
                  onChange={(event) => update({ value: event.target.value })}
                  placeholder="{{correlationId}}"
                />
              )}
            </div>
            )}
          />
        </IntegrationSection>

        {apiDraft.httpMethod !== 'GET' && apiDraft.httpMethod !== 'HEAD' && (
          <IntegrationSection
            className="lari-template-editor"
            icon={<lariIcons.code aria-hidden />}
            title={t('Body template')}
            subtitle={t('JSON sent to the endpoint')}
            extra={templateParameters.length > 0 ? (
              <div className="lari-template-editor__chips" role="group" aria-label={t('Insert a parameter')}>
                {templateParameters.map((parameter) => (
                  <Button
                    key={parameter.name}
                    size="small"
                    className="lari-template-editor__chip"
                    onClick={() => setApiDraft({
                      ...apiDraft,
                      bodyTemplate: `${apiDraft.bodyTemplate}{{${parameter.name}}}`,
                    })}
                  >
                    {`{{${parameter.name}}}`}
                  </Button>
                ))}
              </div>
            ) : undefined}
          >
            <FormTextarea
              aria-label={t('Body template')}
              className="lari-template-editor__input"
              value={apiDraft.bodyTemplate}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                bodyTemplate: event.target.value,
              })}
              spellCheck={false}
              rows={9}
            />
          </IntegrationSection>
        )}

        <LariFormSection variant="card" title={t('Policy')} description={t('Who may call the tool, and how it is run.')}>
          <FormGrid columns="auto">
            <FormToggleField
              label={t('Status')}
              optionLabel={t('Active')}
              control="switch"
              checked={apiDraft.isEnabled}
              onChange={(isEnabled) => setApiDraft({ ...apiDraft, isEnabled })}
            />
            <FormToggleField
              label={t('Approval')}
              optionLabel={t('Require approval')}
              control="switch"
              checked={apiDraft.requiresApproval}
              onChange={(requiresApproval) => setApiDraft({ ...apiDraft, requiresApproval })}
            />
            <FormField label={t('Risk')}>
              <FormSelect
                aria-label={t('Tool risk')}
                value={apiDraft.risk}
                onChange={(event) => setApiDraft({
                  ...apiDraft,
                  risk: event.target.value as IntegrationToolRisk,
                })}
              >
                {INTEGRATION_TOOL_RISK_OPTIONS
                  .map((risk) => <option key={risk} value={risk}>{toolRiskDescription(risk)}</option>)}
              </FormSelect>
            </FormField>
            <FormField label={t('Timeout (1 to 120 seconds)')}>
              <FormNumber
                min={1}
                max={120}
                value={apiDraft.timeoutSeconds}
                onChange={(timeoutSeconds) => setApiDraft({
                  ...apiDraft,
                  timeoutSeconds: timeoutSeconds ?? apiDraft.timeoutSeconds,
                })}
              />
            </FormField>
            <FormField label={t('Roles')}>
              <MultiSelect
                aria-label={t('Allowed roles')}
                placeholder={t('Select allowed roles')}
                searchPlaceholder={t('Search roles')}
                options={Array.from(new Set([...ROLES, ...apiDraft.requiredRoles])).map((value) => ({ value, label: value }))}
                value={apiDraft.requiredRoles}
                onChange={(requiredRoles) => setApiDraft({ ...apiDraft, requiredRoles })}
              />
            </FormField>
            <FormField label={t('Permissions')} hint={apiDraft.requiredPermissions.length === 0 ? t(NO_PERMISSION_HINT) : undefined}>
              <MultiSelect
                aria-label={t('Permissions')}
                placeholder={t('Select permissions')}
                searchPlaceholder={t('Search permissions')}
                options={permissionOptions.map((value) => ({ value, label: permissionLabel(value) }))}
                value={apiDraft.requiredPermissions}
                onChange={(requiredPermissions) => setApiDraft({ ...apiDraft, requiredPermissions })}
              />
            </FormField>
          </FormGrid>
        </LariFormSection>

        {editingApi && (
          <IntegrationSection className="lari-tool-test" icon={<FlaskConical aria-hidden />} title={t('Controlled test')} subtitle={t('Runs the call now')}>
            <FormTextarea
              aria-label={t('Test arguments (JSON)')}
              className="lari-tool-test__input"
              value={testArguments}
              onChange={(event) => setTestArguments(event.target.value)}
              rows={5}
              spellCheck={false}
            />
            <div className="lari-tool-test__actions">
              <Button icon={<FlaskConical aria-hidden className="lari-u-font-size-14px" />} onClick={testApi} disabled={isSaving}>
                {t('Run test')}
              </Button>
            </div>
            {testResult && <LariCodeBlock code={testResult} label={t('Result')} />}
          </IntegrationSection>
        )}
        </Modal>
      )}
    </>
  );
}
