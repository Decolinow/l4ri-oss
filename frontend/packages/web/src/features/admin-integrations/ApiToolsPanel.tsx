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
import {
  ExperimentOutlined as FlaskConical, LoadingOutlined as Loader2, SaveOutlined as Save, DeleteOutlined as Trash2 } from '@ant-design/icons';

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
export const ACTIVITY_LABEL_HINT =
  'Shown in the chat while the tool runs, for example "Looking up order ${orderId}". '
  + 'Use ${parameter} to insert an argument. Leave empty to show "Using <tool name>".';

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
      onNotice(`Tool ${saved.name} published as ${saved.exposedName}.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save tool.');
    } finally {
      setIsSaving(false);
    }
  };

  const deleteApi = async (tool: ApiTool) => {
    if (!(await confirm(`Delete the tool ${tool.name}?`))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(
        `/api/admin/integrations/api-tools/${tool.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error('Could not delete the tool.');
      await onReload();
      setEditingApi(null);
      closeEditor();
      onNotice('API tool deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete tool.');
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
      onError(error instanceof Error ? error.message : 'Failed to test tool.');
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

  return (
    <>
      <EntityTable
        newLabel="New API tool"
        onNew={() => beginApi()}
        items={apiTools}
        getKey={(tool) => tool.id}
        onEdit={(tool) => beginApi(tool)}
        onDelete={(tool) => deleteApi(tool)}
        getRowLabel={(tool) => tool.name}
        searchPlaceholder="Search API tools…"
        getSearchText={(tool) => `${tool.name} ${tool.httpMethod} ${tool.endpointTemplate}`}
        emptyState={<EmptyState>Register an endpoint to turn it into a tool.</EmptyState>}
        columns={[
          {
            header: 'Tool',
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
            header: 'Status',
            render: (tool) => (
              <LariStatusTag status={tool.isEnabled ? 'Enabled' : 'Disabled'} />
            ),
          },
        ]}
      />

      {showEditor && (
        <Modal
          title={editingApi ? 'Edit API tool' : 'New API tool'}
          subtitle={(
            <>
              Use placeholders like {'{{customerId}}'} in the URL, headers, and body.
              {editingApi?.exposedName
                ? <> Tool id: <LariCopyChip value={editingApi.exposedName} label="tool id" /></>
                : ' The tool id is generated when saving.'}
            </>
          )}
          icon={<lariIcons.api className="lari-u-font-size-18px" />}
          onClose={closeEditor}
          wide
          footer={(
            <FormFooter onCancel={closeEditor}
              blockedReason={describeMissingFields([
                !apiDraft.name.trim() && 'Friendly name',
                !apiDraft.description.trim() && 'Description for the agent',
                !apiDraft.endpointTemplate.trim() && 'Endpoint template',
                authenticationIncomplete && 'Authentication secret, header name or user name',
              ])}
              danger={editingApi ? (
                <Button type="text" danger icon={<Trash2 className="lari-u-font-size-14px" />} onClick={() => deleteApi(editingApi)} aria-label="Delete" title="Delete">Delete</Button>
              ) : undefined}
            >
              <Button
                type="primary"
                icon={isSaving ? <Loader2  className="spin lari-u-font-size-15px" /> : <Save className="lari-u-font-size-15px" />}
                onClick={saveApi}
                disabled={isSaving
                  || !apiDraft.name.trim()
                  || !apiDraft.description.trim()
                  || !apiDraft.endpointTemplate.trim()
                  || authenticationIncomplete}
              >
                Save API tool
              </Button>
            </FormFooter>
          )}
        >

        <FormGrid columns={2}>
          <FormField label="Friendly name" required>
            <FormInput
              value={apiDraft.name}
              onChange={(event) => setApiDraft({ ...apiDraft, name: event.target.value })}
              placeholder="Look up order"
            />
          </FormField>
          <FormField label="Method">
            <FormSelect
              aria-label="HTTP method"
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
          <FormField label="Description for the agent" span={2} required>
            <FormInput
              value={apiDraft.description}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                description: event.target.value,
              })}
              placeholder="When and why this tool should be used"
            />
          </FormField>
          <FormField label="Endpoint template" span={2} required>
            <FormInput
              value={apiDraft.endpointTemplate}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                endpointTemplate: event.target.value,
              })}
              placeholder="https://api.example.com/orders/{{orderId}}"
            />
          </FormField>
          <FormField label="Activity label" hint={ACTIVITY_LABEL_HINT}>
            <FormInput
              aria-label="Activity label"
              value={apiDraft.annotation}
              maxLength={ACTIVITY_LABEL_MAX_LENGTH}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                annotation: event.target.value,
              })}
              placeholder="Looking up order ${orderId}"
            />
          </FormField>
          <FormField label="Execution" hint={TOOL_EXECUTION_MODE_HINT}>
            <FormSelect
              aria-label="Execution mode"
              value={apiDraft.executionMode}
              onChange={(event) => setApiDraft({
                ...apiDraft,
                executionMode: event.target.value as ToolExecutionMode,
              })}
            >
              {TOOL_EXECUTION_MODE_OPTIONS.map((option) =>
                <option key={option.value} value={option.value}>{option.label}</option>)}
            </FormSelect>
          </FormField>
        </FormGrid>

        <IntegrationSection icon={<lariIcons.parameters />} title="Parameters" subtitle="Contract shown to the model">
          <LariRepeatableFieldList
            className="parameter-list lari-tool-rows"
            items={apiDraft.parameters}
            onChange={(parameters) => setApiDraft({ ...apiDraft, parameters })}
            createItem={() => ({ ...emptyParameter })}
            addLabel="Parameter"
            removeLabel="Remove parameter"
            renderItem={(parameter, index, update) => (
              <div className="parameter-row">
                <FormInput
                  aria-label={`Parameter ${index + 1} name`}
                  value={parameter.name}
                  onChange={(event) => update({ name: event.target.value })}
                  placeholder="orderId"
                />
                <FormSelect
                  aria-label={`Parameter ${index + 1} type`}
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
                  aria-label={`Parameter ${index + 1} description`}
                  value={parameter.description}
                  onChange={(event) => update({ description: event.target.value })}
                  placeholder="Description"
                />
                <FormInput
                  className="parameter-default"
                  aria-label={`Parameter ${index + 1} default value`}
                  value={parameter.defaultValue ?? ''}
                  onChange={(event) => update({
                    defaultValue: event.target.value === '' ? null : event.target.value,
                  })}
                  placeholder="Default (optional)"
                />
                <FormCheckbox
                    checked={parameter.isRequired}
                    onChange={(event) => update({ isRequired: event.target.checked })}
                >required</FormCheckbox>
              </div>
            )}
          />
        </IntegrationSection>

        <IntegrationSection icon={<lariIcons.authentication />} title="Authentication" subtitle="The credential is a reference to a secret">
          <FormGrid columns={2}>
            <FormField label="Authentication type">
              <FormSelect
                aria-label="Authentication type"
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
                  <option key={option.value} value={option.value}>{option.label}</option>
                ))}
              </FormSelect>
            </FormField>
            {apiDraft.authentication.type !== 'None' && (
              <FormField label="Secret" required hint={<SecretsHint />}>
                <SecretKeySelect
                  label="Authentication secret"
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
              <FormField label="Header name" required hint="The header that carries the key, for example X-Api-Key.">
                <FormInput
                  aria-label="Authentication header name"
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
              <FormField label="User name" required hint="The secret holds the password.">
                <FormInput
                  aria-label="Authentication user name"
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
                ? 'A header of this tool still holds a credential: it could not be moved to a secret automatically. '
                : 'A header of this tool holds a credential as its value. '}
              Create a secret, choose it above and remove the header.
            </LariAlert>
          )}
        </IntegrationSection>

        <IntegrationSection icon={<lariIcons.headers />} title="Headers" subtitle="Fixed values or templates. Credentials belong in Authentication.">
          <LariRepeatableFieldList
            className="header-list lari-tool-rows"
            items={apiDraft.headers}
            onChange={(headers) => setApiDraft({ ...apiDraft, headers })}
            createItem={() => ({ key: '', value: '' })}
            addLabel="Header"
            removeLabel="Remove header"
            renderItem={(header, index, update) => (
              <div className="header-row">
              <FormInput
                aria-label={`Header ${index + 1} name`}
                value={header.key}
                onChange={(event) => update({ key: event.target.value })}
                placeholder="X-Correlation-Id"
              />
              {isCredentialHeaderName(header.key) ? (
                <Input.Password
                  aria-label={`Header ${index + 1} value`}
                  className="lari-form-control lari-form-control--full-width"
                  autoComplete="new-password"
                  value={header.value}
                  onChange={(event) => update({ value: event.target.value })}
                  placeholder="Secret value"
                />
              ) : (
                <FormInput
                  aria-label={`Header ${index + 1} value`}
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
            icon={<lariIcons.code />}
            title="Body template"
            subtitle="JSON sent to the endpoint"
            extra={templateParameters.length > 0 ? (
              <div className="lari-template-editor__chips" role="group" aria-label="Insert a parameter">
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
              aria-label="Body template"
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

        <LariFormSection variant="card" title="Policy" description="Who may call the tool, and how it is run.">
          <FormGrid columns="auto">
            <FormToggleField
              label="Status"
              optionLabel="Active"
              control="switch"
              checked={apiDraft.isEnabled}
              onChange={(isEnabled) => setApiDraft({ ...apiDraft, isEnabled })}
            />
            <FormToggleField
              label="Approval"
              optionLabel="Require approval"
              control="switch"
              checked={apiDraft.requiresApproval}
              onChange={(requiresApproval) => setApiDraft({ ...apiDraft, requiresApproval })}
            />
            <FormField label="Risk">
              <FormSelect
                aria-label="Tool risk"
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
            <FormField label="Timeout (1 to 120 seconds)">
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
            <FormField label="Roles">
              <MultiSelect
                aria-label="Allowed roles"
                placeholder="Select allowed roles"
                searchPlaceholder="Search roles"
                options={Array.from(new Set([...ROLES, ...apiDraft.requiredRoles])).map((value) => ({ value, label: value }))}
                value={apiDraft.requiredRoles}
                onChange={(requiredRoles) => setApiDraft({ ...apiDraft, requiredRoles })}
              />
            </FormField>
            <FormField label="Permissions">
              <MultiSelect
                aria-label="Permissions"
                placeholder="Select permissions"
                searchPlaceholder="Search permissions"
                options={permissionOptions.map((value) => ({ value, label: permissionLabel(value) }))}
                value={apiDraft.requiredPermissions}
                onChange={(requiredPermissions) => setApiDraft({ ...apiDraft, requiredPermissions })}
              />
            </FormField>
          </FormGrid>
        </LariFormSection>

        {editingApi && (
          <IntegrationSection className="lari-tool-test" icon={<FlaskConical />} title="Controlled test" subtitle="Runs the call now">
            <FormTextarea
              aria-label="Test arguments (JSON)"
              className="lari-tool-test__input"
              value={testArguments}
              onChange={(event) => setTestArguments(event.target.value)}
              rows={5}
              spellCheck={false}
            />
            <div className="lari-tool-test__actions">
              <Button icon={<FlaskConical className="lari-u-font-size-14px" />} onClick={testApi} disabled={isSaving}>
                Run test
              </Button>
            </div>
            {testResult && <LariCodeBlock code={testResult} label="Result" />}
          </IntegrationSection>
        )}
        </Modal>
      )}
    </>
  );
}
