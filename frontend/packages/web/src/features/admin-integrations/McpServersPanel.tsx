import { toolRiskDescription } from '../../utils/labels';
import { LariTechnicalDetails } from '../../design-system/components/LariTechnicalDetails';
import React, { useState } from 'react';
import {
  LariFormField as FormField,
  LariFormGrid as FormGrid,
  LariFormFooter as FormFooter,
  LariFormInput as FormInput,
  LariFormToggleField as FormToggleField,
  describeMissingFields,
} from '../../design-system/components/LariForm';
import { LariCopyChip } from '../../design-system/components/LariCopyChip';
import { LariSettingToggle } from '../../design-system/components/LariSettingToggle';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { IntegrationSection } from './IntegrationSection';
import { ToolDescription } from './ToolDescription';
import {
  LariDataTable as EntityTable,
  LariEmptyState as EmptyState,
  LariFormCheckbox as FormCheckbox,
  LariFormSelect as FormSelect,
  LariModal as Modal,
  LariMultiSelect as MultiSelect,
  LariRepeatableFieldList,
} from '../../design-system/components';
import { LariAlert } from '../../design-system/components/LariAlert';
import { isCredentialVariableName, SecretKeySelect, SecretsHint } from './secretReferences';
import { ACTIVITY_LABEL_HINT, ACTIVITY_LABEL_MAX_LENGTH } from './ApiToolsPanel';
import { useAuth } from '../../app/AuthContext';
import { useRegisteredAdminPermissionGroups } from '../../app/frontend/frontendHostContext';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useLariConfirm } from '../../design-system/hooks';
import {
  ApiToolAuthenticationType,
  INTEGRATION_TOOL_RISK_OPTIONS,
  IntegrationToolRisk,
  MCP_AUTHENTICATION_OPTIONS,
  MCP_TRANSPORT_OPTIONS,
  ManagedMcpTool,
  McpOAuthAuthorization,
  McpOAuthPreview,
  McpOAuthStatus,
  McpServer,
  McpTransport,
  TOOL_EXECUTION_MODE_HINT,
  TOOL_EXECUTION_MODE_OPTIONS,
  ToolExecutionMode,
} from '../../types';
import { getAdminPermissionIds, permissionLabel, ROLES } from '../admin/accessControl';
import { Button, Typography } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import {
  OAuthConnectionInfo,
  OAuthReviewDialog,
  OAuthStatusChip,
  oauthRowActions,
} from './McpOAuth';
import {
  ReloadOutlined as RefreshCw, SaveOutlined as Save, CloudServerOutlined as Server, DeleteOutlined as Trash2 } from '@ant-design/icons';

/** One environment variable: a plain value, or (secret) the key of a tenant secret. */
interface EnvironmentRow {
  name: string;
  value: string;
  secret: boolean;
}

/** What the authentication select offers: the header types of API tools, plus the OAuth sign-in of a remote server. */
type McpAuthMode = ApiToolAuthenticationType | 'OAuth';

const emptyMcpAuthentication = {
  type: 'None' as McpAuthMode,
  secretKey: '',
  headerName: '',
};

const emptyMcpOAuth = { clientId: '', clientSecretKey: '', scopes: '' };

/** The reason a remote server address cannot be saved, or null. The server applies the operator policy on top of this. */
export function mcpUrlProblem(value: string): string | null {
  const text = value.trim();
  if (!text) return null;
  let url: URL;
  try {
    url = new URL(text);
  } catch {
    return 'Enter an absolute URL, for example https://mcp.example.com/mcp.';
  }
  if (url.protocol !== 'https:' && url.protocol !== 'http:') return 'The URL must start with https:// (or http:// for a local server).';
  if (url.username || url.password) return 'The URL must not contain a user name or password. Use the authentication below.';
  if (url.search || url.hash) return 'The URL must not contain a query string or a fragment. Use the authentication below for a credential.';
  return null;
}

const emptyMcpDraft = {
  name: '',
  transport: 'stdio' as McpTransport,
  url: '',
  authentication: emptyMcpAuthentication,
  oauth: emptyMcpOAuth,
  command: '',
  arguments: '',
  workingDirectory: '',
  isEnabled: true,
  environment: [] as EnvironmentRow[],
};

function environmentRows(server: McpServer): EnvironmentRow[] {
  return [
    ...Object.entries(server.environmentVariables ?? {}).map(([name, value]) => ({ name, value, secret: false })),
    ...Object.entries(server.secretEnvironmentVariables ?? {}).map(([name, value]) => ({ name, value, secret: true })),
  ];
}

export function McpServersPanel({
  mcpServers,
  secretKeys = [],
  oauthEnabled = false,
  onReload,
  onServerUpdated,
  onNotice,
  onError,
}: {
  mcpServers: McpServer[];
  /** Keys of the tenant's secrets (names only), offered as environment references. */
  secretKeys?: string[];
  /** The operator switch for OAuth sign-in (system status `mcp.oauthEnabled`): the select offers it only when true. */
  oauthEnabled?: boolean;
  onReload: () => Promise<void>;
  onServerUpdated: (server: McpServer) => void;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  const adminPermissionGroups = useRegisteredAdminPermissionGroups();
  const { apiFetch } = useAuth();
  const requestJson = useApiRequest();
  const { confirm } = useLariConfirm();
  const [editingMcp, setEditingMcp] = useState<McpServer | null>(null);
  const [mcpDraft, setMcpDraft] = useState(emptyMcpDraft);
  const [isSaving, setIsSaving] = useState(false);
  const [showEditor, setShowEditor] = useState(false);

  const beginMcp = (server?: McpServer) => {
    setEditingMcp(server || null);
    setMcpDraft(server
      ? {
          name: server.name,
          transport: (server.transport || 'stdio') as McpTransport,
          url: server.url ?? '',
          authentication: {
            type: (server.oauth ? 'OAuth' : server.authentication?.type ?? 'None') as McpAuthMode,
            secretKey: server.authentication?.secretKey ?? '',
            headerName: server.authentication?.headerName ?? '',
          },
          oauth: {
            clientId: server.oauth?.clientId ?? '',
            clientSecretKey: server.oauth?.clientSecretKey ?? '',
            scopes: server.oauth?.scopes ?? '',
          },
          command: server.command,
          arguments: server.arguments,
          workingDirectory: server.workingDirectory || '',
          isEnabled: server.isEnabled,
          environment: environmentRows(server),
        }
      : emptyMcpDraft);
    setShowEditor(true);
  };

  const closeEditor = () => setShowEditor(false);

  const isRemote = mcpDraft.transport !== 'stdio';
  const urlProblem = isRemote ? mcpUrlProblem(mcpDraft.url) : null;
  const usesOAuth = isRemote && mcpDraft.authentication.type === 'OAuth';
  const authenticationIncomplete = isRemote && mcpDraft.authentication.type !== 'None' && !usesOAuth
    && (!mcpDraft.authentication.secretKey
      || (mcpDraft.authentication.type === 'ApiKey' && !mcpDraft.authentication.headerName.trim()));
  const missingFields = [
    !mcpDraft.name.trim() && 'Name',
    !isRemote && !mcpDraft.command.trim() && 'Command',
    isRemote && !mcpDraft.url.trim() && 'URL',
    isRemote && urlProblem && 'URL (a valid address)',
    authenticationIncomplete && 'Authentication secret or header name',
  ];
  const cannotSave = missingFields.some(Boolean);

  const saveMcp = async () => {
    setIsSaving(true);
    onError(null);
    try {
      const saved = await requestJson(
        editingMcp
          ? `/api/admin/integrations/mcp-servers/${editingMcp.id}`
          : '/api/admin/integrations/mcp-servers',
        {
          method: editingMcp ? 'PUT' : 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(isRemote
            ? {
                // A remote server is reached by URL: no command, arguments, working directory or environment.
                name: mcpDraft.name,
                transport: mcpDraft.transport,
                url: mcpDraft.url.trim(),
                ...(usesOAuth
                  ? {
                      // OAuth and a header authentication exclude each other: only one of the two members is sent.
                      oauth: {
                        clientId: mcpDraft.oauth.clientId.trim() || undefined,
                        clientSecretKey: mcpDraft.oauth.clientSecretKey || undefined,
                        scopes: mcpDraft.oauth.scopes.trim() || undefined,
                      },
                    }
                  : {
                      // Always sent: a None type clears the stored authentication, which a missing member would keep.
                      authentication: mcpDraft.authentication.type === 'None'
                        ? { type: 'None' }
                        : {
                            type: mcpDraft.authentication.type,
                            secretKey: mcpDraft.authentication.secretKey,
                            headerName: mcpDraft.authentication.type === 'ApiKey'
                              ? mcpDraft.authentication.headerName.trim()
                              : undefined,
                          },
                      // A server that signed in with OAuth drops it when it moves to a header or to none.
                      ...(editingMcp?.oauth ? { oauth: null } : {}),
                    }),
                isEnabled: mcpDraft.isEnabled,
              }
            : {
                name: mcpDraft.name,
                transport: mcpDraft.transport,
                command: mcpDraft.command,
                arguments: mcpDraft.arguments,
                workingDirectory: mcpDraft.workingDirectory,
                isEnabled: mcpDraft.isEnabled,
                // Both maps are always sent: a plain value goes to the first, a secret row sends only the secret's key.
                environmentVariables: Object.fromEntries(mcpDraft.environment
                  .filter((row) => !row.secret && row.name.trim() && row.value.trim())
                  .map((row) => [row.name.trim(), row.value])),
                secretEnvironmentVariables: Object.fromEntries(mcpDraft.environment
                  .filter((row) => row.secret && row.name.trim() && row.value.trim())
                  .map((row) => [row.name.trim(), row.value])),
              }),
        }
      ) as McpServer;
      await onReload();
      beginMcp(saved);
      onNotice(`MCP server ${saved.name} saved.`);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to save MCP server.');
    } finally {
      setIsSaving(false);
    }
  };

  const discoverMcp = async () => {
    if (!editingMcp) return;
    setIsSaving(true);
    onError(null);
    try {
      const server = await requestJson(
        `/api/admin/integrations/mcp-servers/${editingMcp.id}/discover`,
        { method: 'POST' }
      ) as McpServer;
      await onReload();
      beginMcp(server);
      onNotice(`${server.tools.length} tools discovered on ${server.name}.`);
    } catch (error) {
      await onReload();
      onError(error instanceof Error ? error.message : 'Failed to discover tools.');
    } finally {
      setIsSaving(false);
    }
  };

  const [oauthReview, setOauthReview] = useState<{ server: McpServer; preview: McpOAuthPreview } | null>(null);
  const [oauthBusy, setOauthBusy] = useState(false);
  const [oauthAnnouncement, setOauthAnnouncement] = useState('');

  /** Runs the review step: discovery on the server side, then the dialog. Nothing leaves this host yet. */
  const connectOAuth = async (server: McpServer) => {
    setOauthBusy(true);
    onError(null);
    try {
      const preview = await requestJson(
        `/api/admin/integrations/mcp-servers/${server.id}/oauth/preview`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ scopes: server.oauth?.scopes?.trim() || undefined }),
        }
      ) as McpOAuthPreview;
      setOauthReview({ server, preview });
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Could not prepare the sign-in.');
    } finally {
      setOauthBusy(false);
    }
  };

  /** Continue to sign in: creates the attempt and sends this window to the authorization server. */
  const continueOAuth = async () => {
    if (!oauthReview) return;
    setOauthBusy(true);
    onError(null);
    try {
      const authorization = await requestJson(
        `/api/admin/integrations/mcp-servers/${oauthReview.server.id}/oauth/authorize`,
        {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ scopes: oauthReview.server.oauth?.scopes?.trim() || undefined }),
        }
      ) as McpOAuthAuthorization;
      window.location.assign(authorization.authorizationUrl);
    } catch (error) {
      setOauthReview(null);
      onError(error instanceof Error ? error.message : 'Could not start the sign-in.');
    } finally {
      setOauthBusy(false);
    }
  };

  /** The confirmation (the stored token is deleted and revoked) is asked before this runs. */
  const disconnectOAuth = async (server: McpServer) => {
    setOauthBusy(true);
    onError(null);
    try {
      const status = await requestJson(
        `/api/admin/integrations/mcp-servers/${server.id}/oauth/disconnect`,
        { method: 'POST' }
      ) as McpOAuthStatus;
      const updated: McpServer = { ...server, oauthStatus: status };
      onServerUpdated(updated);
      setEditingMcp((current) => (current?.id === server.id ? updated : current));
      const message = `${server.name} is disconnected.`;
      setOauthAnnouncement(message);
      onNotice(message);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Could not disconnect the server.');
    } finally {
      setOauthBusy(false);
    }
  };

  const confirmDisconnectOAuth = async (server: McpServer) => {
    if (!(await confirm('The stored token is deleted and the authorization server is asked to revoke it.', {
      title: `Disconnect ${server.name}?`,
      confirmLabel: 'Disconnect',
    }))) return;
    await disconnectOAuth(server);
  };

  const deleteMcp = async (server: McpServer) => {
    if (!(await confirm(`Delete the MCP server ${server.name}?`))) return;
    setIsSaving(true);
    try {
      const response = await apiFetch(
        `/api/admin/integrations/mcp-servers/${server.id}`,
        { method: 'DELETE' }
      );
      if (!response.ok) throw new Error('Could not delete the MCP server.');
      await onReload();
      setEditingMcp(null);
      closeEditor();
      onNotice('MCP server deleted.');
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to delete MCP server.');
    } finally {
      setIsSaving(false);
    }
  };

  const updateMcpTool = async (
    tool: ManagedMcpTool,
    patch: Partial<ManagedMcpTool>
  ) => {
    if (!editingMcp) return;
    setIsSaving(true);
    onError(null);
    try {
      const server = await requestJson(
        `/api/admin/integrations/mcp-servers/${editingMcp.id}/tools/`
          + encodeURIComponent(tool.exposedName),
        {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            isEnabled: patch.isEnabled ?? tool.isEnabled,
            risk: patch.risk ?? tool.risk,
            requiresApproval: patch.requiresApproval ?? tool.requiresApproval,
            requiredRoles: patch.requiredRoles ?? tool.requiredRoles,
            requiredPermissions:
              patch.requiredPermissions ?? tool.requiredPermissions,
            // The server replaces the label on every save, so the stored one is always sent back.
            annotation: patch.annotation ?? tool.annotation ?? null,
            // Sent explicitly: an omitted mode would keep the stored one, but the form state is the truth it shows.
            executionMode: patch.executionMode ?? tool.executionMode ?? 'Inline',
          }),
        }
      ) as McpServer;
      onServerUpdated(server);
      setEditingMcp(server);
    } catch (error) {
      onError(error instanceof Error ? error.message : 'Failed to update MCP tool.');
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <>
      <EntityTable
        newLabel="New MCP server"
        onNew={() => beginMcp()}
        items={mcpServers}
        getKey={(server) => server.id}
        onEdit={(server) => beginMcp(server)}
        onDelete={(server) => deleteMcp(server)}
        rowActions={(server) => oauthRowActions(
          server,
          { connect: (target) => void connectOAuth(target), disconnect: (target) => void disconnectOAuth(target) },
          oauthBusy,
        )}
        // Edit, Connect, Disconnect and Delete stay visible on a row that signs in with OAuth.
        maxRowActions={mcpServers.some((server) => server.oauth) ? 4 : undefined}
        getRowLabel={(server) => server.name}
        searchPlaceholder="Search MCP servers…"
        getSearchText={(server) => `${server.name} ${server.command} ${server.url ?? ''} ${server.transport ?? ''} ${server.status}`}
        emptyState={<EmptyState>Register a stdio, HTTP or SSE server to discover its tools.</EmptyState>}
        columns={[
          {
            header: 'Server',
            render: (server) => (
              <div className="entity-table__title">
                <span className="mcp-server-icon"><Server className="lari-u-font-size-15px" /></span>
                <div>
                  <strong>{server.name}</strong>
                  <small>{server.tools.length} tools</small>
                </div>
              </div>
            ),
          },
          {
            header: 'Status',
            render: (server) => (
              <LariStatusTag status={server.status} />
            ),
          },
          ...(mcpServers.some((server) => server.oauth)
            ? [{
                header: 'Sign-in',
                key: 'oauth',
                render: (server: McpServer) => (server.oauth ? <OAuthStatusChip status={server.oauthStatus} /> : null),
              }]
            : []),
        ]}
      />

      <div className="sr-only" role="status" aria-live="polite">{oauthAnnouncement}</div>

      {oauthReview && (
        <OAuthReviewDialog
          preview={oauthReview.preview}
          busy={oauthBusy}
          onContinue={() => void continueOAuth()}
          onCancel={() => setOauthReview(null)}
        />
      )}

      {showEditor && (
        <Modal
          title={editingMcp ? 'Configure server' : 'New server'}
          subtitle={isRemote
            ? 'The host operator decides which servers can be reached, and its tools stay disabled until reviewed.'
            : 'The process starts without a shell, and its tools stay disabled until reviewed.'}
          icon={<lariIcons.api className="lari-u-font-size-18px" />}
          onClose={closeEditor}
          wide
          footer={(
            <FormFooter onCancel={closeEditor}
              blockedReason={describeMissingFields(missingFields)}
              danger={editingMcp ? (
                <Button type="text" danger icon={<Trash2 className="lari-u-font-size-14px" />} onClick={() => deleteMcp(editingMcp)} aria-label="Delete" title="Delete">Delete</Button>
              ) : undefined}
            >
              <Button
                type="primary"
                icon={<Save className="lari-u-font-size-14px" />}
                onClick={saveMcp}
                disabled={isSaving || cannotSave}
              >
                Save MCP server
              </Button>
            </FormFooter>
          )}
        >
        <FormGrid columns={2}>
          <FormField
            label="Transport"
            hint={isRemote
              ? 'HTTP is MCP Streamable HTTP; SSE is the earlier HTTP with server-sent events.'
              : 'A local process that speaks MCP on its standard input and output.'}
          >
            <FormSelect
              aria-label="Transport"
              value={mcpDraft.transport}
              onChange={(event) => setMcpDraft({ ...mcpDraft, transport: event.target.value as McpTransport })}
            >
              {MCP_TRANSPORT_OPTIONS.map((option) => (
                <option key={option.value} value={option.value}>{option.label}</option>
              ))}
            </FormSelect>
          </FormField>
          <FormField label="Name" required>
            <FormInput
              value={mcpDraft.name}
              onChange={(event) => setMcpDraft({ ...mcpDraft, name: event.target.value })}
              placeholder="Filesystem MCP"
            />
          </FormField>
          {isRemote ? (
            <FormField
              label="URL"
              required
              span={2}
              error={urlProblem}
              hint={(
                <>
                  Ask the host operator to allow this host. Only https is accepted (http works for a loopback host the operator
                  has listed by its exact name). Redirects are not followed.
                  <LariTechnicalDetails>
                    Settings the operator changes: <code>Lari:Runtime:Mcp:AllowedHosts</code> lists the allowed hosts and{' '}
                    <code>Lari:Runtime:Mcp:AllowInsecureLoopback</code> permits http on a listed loopback host.
                  </LariTechnicalDetails>
                </>
              )}
            >
              <FormInput
                aria-label="URL"
                value={mcpDraft.url}
                onChange={(event) => setMcpDraft({ ...mcpDraft, url: event.target.value })}
                placeholder={mcpDraft.transport === 'sse' ? 'https://mcp.example.com/sse' : 'https://mcp.example.com/mcp'}
              />
            </FormField>
          ) : (
            <>
              <FormField label="Command" required>
                <FormInput
                  value={mcpDraft.command}
                  onChange={(event) => setMcpDraft({
                    ...mcpDraft,
                    command: event.target.value,
                  })}
                  placeholder="npx"
                />
              </FormField>
              <FormField label="Working directory (optional)">
                <FormInput
                  value={mcpDraft.workingDirectory}
                  onChange={(event) => setMcpDraft({
                    ...mcpDraft,
                    workingDirectory: event.target.value,
                  })}
                />
              </FormField>
              <FormField label="Arguments" span={2}>
                <FormInput
                  value={mcpDraft.arguments}
                  onChange={(event) => setMcpDraft({
                    ...mcpDraft,
                    arguments: event.target.value,
                  })}
                  placeholder="-y @modelcontextprotocol/server-filesystem C:\workspace"
                />
              </FormField>
            </>
          )}
        </FormGrid>

        <div className="lari-integration-toggle">
          <LariSettingToggle
            title="Server active"
            description="An inactive server stays registered, but agents cannot use its tools."
            checked={mcpDraft.isEnabled}
            onChange={(isEnabled) => setMcpDraft({ ...mcpDraft, isEnabled })}
          />
        </div>

        {isRemote && (
          <IntegrationSection
            icon={<lariIcons.authentication />}
            title="Authentication"
            subtitle={usesOAuth
              ? 'The server signs in through a browser. Save it first, then connect; the token is stored encrypted and renewed.'
              : 'A header taken from a secret and sent with every request to this server'}
          >
            <FormGrid columns={2}>
              <FormField label="Authentication type">
                <FormSelect
                  aria-label="Authentication type"
                  value={mcpDraft.authentication.type}
                  onChange={(event) => setMcpDraft({
                    ...mcpDraft,
                    authentication: {
                      ...mcpDraft.authentication,
                      type: event.target.value as ApiToolAuthenticationType,
                    },
                  })}
                >
                  {MCP_AUTHENTICATION_OPTIONS.map((option) => (
                    <option key={option.value} value={option.value}>{option.label}</option>
                  ))}
                  {(oauthEnabled || usesOAuth) && <option value="OAuth">OAuth sign-in</option>}
                </FormSelect>
              </FormField>
              {usesOAuth && (
                <>
                  <FormField
                    label="Client ID"
                    hint="Optional. Leave empty to register the client with the authorization server automatically, when the operator allows it."
                  >
                    <FormInput
                      aria-label="OAuth client ID"
                      value={mcpDraft.oauth.clientId}
                      onChange={(event) => setMcpDraft({ ...mcpDraft, oauth: { ...mcpDraft.oauth, clientId: event.target.value } })}
                    />
                  </FormField>
                  <FormField label="Client secret" hint={<SecretsHint />}>
                    <SecretKeySelect
                      label="OAuth client secret"
                      value={mcpDraft.oauth.clientSecretKey}
                      secretKeys={secretKeys}
                      allowEmpty
                      onChange={(clientSecretKey) => setMcpDraft({ ...mcpDraft, oauth: { ...mcpDraft.oauth, clientSecretKey } })}
                    />
                  </FormField>
                  <FormField label="Scopes" span={2} hint="Space separated. Empty means the scopes the server asks for.">
                    <FormInput
                      aria-label="OAuth scopes"
                      value={mcpDraft.oauth.scopes}
                      onChange={(event) => setMcpDraft({ ...mcpDraft, oauth: { ...mcpDraft.oauth, scopes: event.target.value } })}
                      placeholder="as the server asks"
                    />
                  </FormField>
                </>
              )}
              {mcpDraft.authentication.type !== 'None' && !usesOAuth && (
                <FormField label="Secret" required hint={<SecretsHint />}>
                  <SecretKeySelect
                    label="Authentication secret"
                    value={mcpDraft.authentication.secretKey}
                    secretKeys={secretKeys}
                    onChange={(secretKey) => setMcpDraft({
                      ...mcpDraft,
                      authentication: { ...mcpDraft.authentication, secretKey },
                    })}
                  />
                </FormField>
              )}
              {mcpDraft.authentication.type === 'ApiKey' && (
                <FormField label="Header name" required hint="The header that carries the key, for example X-Api-Key.">
                  <FormInput
                    aria-label="Authentication header name"
                    value={mcpDraft.authentication.headerName}
                    onChange={(event) => setMcpDraft({
                      ...mcpDraft,
                      authentication: { ...mcpDraft.authentication, headerName: event.target.value },
                    })}
                    placeholder="X-Api-Key"
                  />
                </FormField>
              )}
            </FormGrid>
            {usesOAuth && (
              <div className="mcp-oauth-section">
                {editingMcp?.oauth ? (
                  <>
                    <OAuthStatusChip status={editingMcp.oauthStatus} />
                    <OAuthConnectionInfo status={editingMcp.oauthStatus} />
                    <div className="mcp-oauth-section__actions">
                      <Button
                        type="primary"
                        onClick={() => void connectOAuth(editingMcp)}
                        disabled={oauthBusy || isSaving}
                      >
                        {(editingMcp.oauthStatus?.status ?? 'NotConnected') === 'NotConnected' ? 'Connect' : 'Reconnect'}
                      </Button>
                      {(editingMcp.oauthStatus?.status ?? 'NotConnected') !== 'NotConnected' && (
                        <Button danger onClick={() => void confirmDisconnectOAuth(editingMcp)} disabled={oauthBusy || isSaving}>
                          Disconnect
                        </Button>
                      )}
                    </div>
                  </>
                ) : (
                  <small>Save the server to connect it.</small>
                )}
              </div>
            )}
          </IntegrationSection>
        )}

        {!isRemote && (
        <IntegrationSection
          icon={<lariIcons.settings />}
          title="Environment variables"
          subtitle="A plain value, or a reference to a secret that is read when the process starts"
        >
          <LariRepeatableFieldList
            className="header-list lari-tool-rows"
            items={mcpDraft.environment}
            onChange={(environment) => setMcpDraft({ ...mcpDraft, environment })}
            createItem={() => ({ name: '', value: '', secret: false })}
            addLabel="Variable"
            removeLabel="Remove variable"
            renderItem={(row, index, update) => (
              <div className="header-row">
                <FormInput
                  aria-label={`Variable ${index + 1} name`}
                  value={row.name}
                  onChange={(event) => update({ name: event.target.value })}
                  placeholder="GITHUB_TOKEN"
                />
                <FormCheckbox
                  checked={row.secret}
                  onChange={(event) => update({ secret: event.target.checked, value: '' })}
                >secret</FormCheckbox>
                {row.secret ? (
                  <SecretKeySelect
                    label={`Variable ${index + 1} secret`}
                    value={row.value}
                    secretKeys={secretKeys}
                    onChange={(value) => update({ value })}
                  />
                ) : (
                  <FormInput
                    aria-label={`Variable ${index + 1} value`}
                    value={row.value}
                    onChange={(event) => update({ value: event.target.value })}
                    placeholder="Plain value"
                  />
                )}
              </div>
            )}
          />
          {mcpDraft.environment.some((row) => row.secret) && <small><SecretsHint /></small>}
          {mcpDraft.environment.some((row) => !row.secret && isCredentialVariableName(row.name)) && (
            <LariAlert tone="warning">
              A variable named like a credential holds a plain value. Switch it to a secret so the value is stored in Secrets.
            </LariAlert>
          )}
          {editingMcp?.credentialMigrationFailed && (
            <LariAlert tone="warning">
              Credential values of this server could not be moved to secrets automatically. Switch them to secrets here.
            </LariAlert>
          )}
        </IntegrationSection>
        )}

        {editingMcp?.lastError && (
          <LariAlert tone="error" heading="Last error">{editingMcp.lastError}</LariAlert>
        )}
        {editingMcp && (
          <IntegrationSection
            icon={<lariIcons.tool />}
            title="Discovered tools"
            subtitle="Review each capability before enabling it"
            extra={(
              <>
                {editingMcp.status === 'Ready' && <LariStatusTag status="Synced" tone="success" />}
                <Button
                  type="link"
                  icon={<RefreshCw className={[isSaving ? 'spin' : '', 'lari-u-font-size-14px'].filter(Boolean).join(' ')} />}
                  onClick={discoverMcp}
                  disabled={isSaving}
                >
                  Discover tools
                </Button>
              </>
            )}
          >
            {editingMcp.tools.length === 0 && (
              <EmptyState>Save the server and run tool discovery.</EmptyState>
            )}
            <div className="lari-tool-card-list">
              {editingMcp.tools.map((tool) => (
              <article key={tool.exposedName} className="lari-tool-card">
                <header className="lari-tool-card__header">
                  <div className="lari-tool-card__title">
                    <strong>{tool.sourceName}</strong>
                    <LariCopyChip value={tool.exposedName} label="tool id" />
                    <Typography.Text type="secondary" className="lari-tool-card__count">
                      {tool.parameters.length === 1 ? '1 parameter' : `${tool.parameters.length} parameters`}
                    </Typography.Text>
                  </div>
                  <ToolDescription text={tool.description} />
                </header>
                <FormGrid columns="auto">
                  <FormToggleField
                    label="Status"
                    optionLabel="Enabled"
                    control="switch"
                    checked={tool.isEnabled}
                    disabled={isSaving}
                    onChange={(isEnabled) => updateMcpTool(tool, { isEnabled })}
                  />
                  <FormToggleField
                    label="Approval"
                    optionLabel="Require approval"
                    control="switch"
                    checked={tool.requiresApproval}
                    disabled={isSaving}
                    onChange={(requiresApproval) => updateMcpTool(tool, { requiresApproval })}
                  />
                  <FormField label="Risk">
                    <FormSelect
                      aria-label={`Risk for ${tool.sourceName}`}
                      value={tool.risk}
                      disabled={isSaving}
                      onChange={(event) => updateMcpTool(tool, {
                        risk: event.target.value as IntegrationToolRisk,
                      })}
                    >
                      {INTEGRATION_TOOL_RISK_OPTIONS
                        .map((risk) => <option key={risk} value={risk}>{toolRiskDescription(risk)}</option>)}
                    </FormSelect>
                  </FormField>
                </FormGrid>
                <FormGrid columns={2}>
                  <FormField label="Execution" hint={TOOL_EXECUTION_MODE_HINT}>
                    <FormSelect
                      aria-label={`Execution mode for ${tool.sourceName}`}
                      value={tool.executionMode ?? 'Inline'}
                      disabled={isSaving}
                      onChange={(event) => updateMcpTool(tool, {
                        executionMode: event.target.value as ToolExecutionMode,
                      })}
                    >
                      {TOOL_EXECUTION_MODE_OPTIONS.map((option) =>
                        <option key={option.value} value={option.value}>{option.label}</option>)}
                    </FormSelect>
                  </FormField>
                  <FormField label="Activity label" hint={ACTIVITY_LABEL_HINT}>
                    <FormInput
                      key={`${tool.exposedName}:${tool.annotation ?? ''}`}
                      aria-label={`Activity label for ${tool.sourceName}`}
                      defaultValue={tool.annotation ?? ''}
                      maxLength={ACTIVITY_LABEL_MAX_LENGTH}
                      disabled={isSaving}
                      placeholder={`Using ${tool.sourceName}`}
                      onBlur={(event) => {
                        // Saved when the field loses focus, not on every keystroke.
                        if (event.target.value.trim() !== (tool.annotation ?? '')) {
                          void updateMcpTool(tool, { annotation: event.target.value.trim() });
                        }
                      }}
                    />
                  </FormField>
                </FormGrid>
                <FormGrid columns={2}>
                  <FormField label="Roles">
                    <MultiSelect
                      aria-label={`Roles for ${tool.sourceName}`}
                      placeholder="Select roles"
                      searchPlaceholder="Search roles"
                      options={Array.from(new Set([...ROLES, ...tool.requiredRoles])).map((value) => ({ value, label: value }))}
                      value={tool.requiredRoles}
                      disabled={isSaving}
                      onChange={(requiredRoles) => void updateMcpTool(tool, { requiredRoles })}
                    />
                  </FormField>
                  <FormField label="Permissions">
                    <MultiSelect
                      aria-label={`Permissions for ${tool.sourceName}`}
                      placeholder="Select permissions"
                      searchPlaceholder="Search permissions"
                      options={getAdminPermissionIds(adminPermissionGroups, tool.requiredPermissions).map((value) => ({ value, label: permissionLabel(value) }))}
                      value={tool.requiredPermissions}
                      disabled={isSaving}
                      onChange={(requiredPermissions) => void updateMcpTool(tool, { requiredPermissions })}
                    />
                  </FormField>
                </FormGrid>
              </article>
              ))}
            </div>
          </IntegrationSection>
        )}
        </Modal>
      )}
    </>
  );
}
