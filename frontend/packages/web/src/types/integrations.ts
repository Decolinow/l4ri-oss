export type IntegrationToolRisk =
  | 'ReadOnly'
  | 'Write'
  | 'Destructive'
  | 'Privileged';

export const INTEGRATION_TOOL_RISK_OPTIONS: IntegrationToolRisk[] = [
  'ReadOnly',
  'Write',
  'Destructive',
  'Privileged',
];

export interface ApiToolParameter {
  name: string;
  description: string;
  type: 'string' | 'number' | 'integer' | 'boolean' | 'object' | 'array';
  isRequired: boolean;
  defaultValue?: string | null;
}

export type ApiToolAuthenticationType = 'None' | 'Bearer' | 'ApiKey' | 'Basic';

export const API_TOOL_AUTHENTICATION_OPTIONS: Array<{ value: ApiToolAuthenticationType; label: string }> = [
  { value: 'None', label: 'None' },
  { value: 'Bearer', label: 'Bearer token' },
  { value: 'ApiKey', label: 'API key header' },
  { value: 'Basic', label: 'Basic (user name and password)' },
];

/** The credential of an API tool: a reference to a tenant secret, never the value. */
export interface ApiToolAuthentication {
  type: ApiToolAuthenticationType;
  secretKey?: string | null;
  headerName?: string | null;
  username?: string | null;
}

export interface ApiTool {
  id: string;
  tenantId: string;
  name: string;
  exposedName: string;
  description: string;
  httpMethod: string;
  endpointTemplate: string;
  bodyTemplate?: string | null;
  contentType: string;
  headers: Record<string, string>;
  parameters: ApiToolParameter[];
  isEnabled: boolean;
  risk: IntegrationToolRisk;
  requiresApproval: boolean;
  requiredRoles: string[];
  requiredPermissions: string[];
  timeoutSeconds: number;
  authentication?: ApiToolAuthentication | null;
  /** The activity label chat shows while the tool runs, with `${parameter}` placeholders; empty or absent means the generic fallback. */
  annotation?: string | null;
  /** Absent on a tool saved before background tools existed: that reads as `Inline`. */
  executionMode?: ToolExecutionMode;
  /** Moving a credential header into a secret failed; the headers are unchanged. */
  credentialMigrationFailed?: boolean;
  createdAt: string;
  updatedAt: string;
}

/** The transports of an MCP server: a local process, MCP Streamable HTTP, or the earlier HTTP with SSE. */
export type McpTransport = 'stdio' | 'http' | 'sse';

export const MCP_TRANSPORT_OPTIONS: Array<{ value: McpTransport; label: string }> = [
  { value: 'stdio', label: 'stdio (local process)' },
  { value: 'http', label: 'HTTP (Streamable HTTP)' },
  { value: 'sse', label: 'SSE (HTTP with server-sent events)' },
];

/** The authentication types a remote MCP server supports; Basic is for API tools only. */
export const MCP_AUTHENTICATION_OPTIONS = API_TOOL_AUTHENTICATION_OPTIONS
  .filter((option) => option.value !== 'Basic');

/** Where a tool call runs: inside the model turn, or as a durable background action that returns an id at once. */
export type ToolExecutionMode = 'Inline' | 'Background';

export const TOOL_EXECUTION_MODE_OPTIONS: Array<{ value: ToolExecutionMode; label: string }> = [
  { value: 'Inline', label: 'Run inline' },
  { value: 'Background', label: 'Run in background' },
];

export const TOOL_EXECUTION_MODE_HINT =
  'Background tools return immediately with an action id and run outside the conversation. A tool that needs approval waits '
  + 'for the decision without pausing the run; a tool that needs none runs right away, unattended. Either way the result is '
  + 'not sent back automatically: the agent reads it with get_background_action.';

export interface ManagedMcpTool {
  sourceName: string;
  exposedName: string;
  description: string;
  inputSchema: string;
  parameters: Array<{
    name: string;
    description?: string | null;
    typeName: string;
    isRequired: boolean;
    defaultValue?: unknown;
  }>;
  isEnabled: boolean;
  risk: IntegrationToolRisk;
  requiresApproval: boolean;
  requiredRoles: string[];
  requiredPermissions: string[];
  /** The activity label chat shows while the tool runs, with `${parameter}` placeholders; empty or absent means the generic fallback. */
  annotation?: string | null;
  /** Absent on a tool saved before background tools existed: that reads as `Inline`. */
  executionMode?: ToolExecutionMode;
}

/** How a remote MCP server signs in with OAuth: the optional pre-registered client and the scopes to ask for. */
export interface McpOAuthSettings {
  clientId?: string | null;
  /** The key of a tenant secret that holds the client secret, never the value. */
  clientSecretKey?: string | null;
  /** Free text, space separated; empty means the scopes the server asks for. */
  scopes?: string | null;
  registration: 'auto' | 'preRegistered';
  /** One connection shared by the tenant (the default), or each user connects their own account. */
  connectionMode?: 'tenant' | 'user';
}

export type McpOAuthConnectionState = 'NotConnected' | 'Connected' | 'NeedsAuthorization' | 'Failed';

/** The state of the OAuth connection of one MCP server. It never carries a token. */
export interface McpOAuthStatus {
  serverId: string;
  serverName: string;
  status: McpOAuthConnectionState;
  issuerHost?: string | null;
  scopes: string[];
  connectedAt?: string | null;
  connectedBy?: string | null;
  accessTokenExpiresAt?: string | null;
  lastRefreshAt?: string | null;
  hasRefreshToken: boolean;
  registration?: 'preRegistered' | 'dynamic' | 'metadataDocument' | null;
  lastError?: string | null;
  requiredScopes: string[];
}

/** What the review step shows before the browser is sent to the authorization server. */
export interface McpOAuthPreview {
  serverName: string;
  serverUrl: string;
  issuer: string;
  issuerHost: string;
  authorizationHost: string;
  scopes: string[];
  registration: 'preRegistered' | 'dynamic' | 'metadataDocument';
  redirectUri: string;
  refreshExpected: boolean;
}

export interface McpOAuthAuthorization {
  authorizationUrl: string;
  attemptId: string;
  expiresAt: string;
}

export interface McpServer {
  id: string;
  tenantId: string;
  name: string;
  command: string;
  arguments: string;
  workingDirectory?: string | null;
  transport?: string;
  /** The address of an `http` or `sse` server; null for stdio. */
  url?: string | null;
  /** The credential header of a remote server: a reference to a tenant secret, never the value. */
  authentication?: ApiToolAuthentication | null;
  /** OAuth sign-in of a remote server; exclusive with `authentication`. */
  oauth?: McpOAuthSettings | null;
  /** The connection state, present when `oauth` is set. */
  oauthStatus?: McpOAuthStatus | null;
  /** Plain values; the server masks them in responses. */
  environmentVariables?: Record<string, string>;
  /** Variable name to the key of a tenant secret. */
  secretEnvironmentVariables?: Record<string, string>;
  credentialMigrationFailed?: boolean;
  isEnabled: boolean;
  tools: ManagedMcpTool[];
  status: 'NotDiscovered' | 'Ready' | 'Error';
  lastError?: string | null;
  lastDiscoveredAt?: string | null;
  createdAt: string;
  updatedAt: string;
}
