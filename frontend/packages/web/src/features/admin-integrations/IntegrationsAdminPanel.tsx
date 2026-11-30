import React, { useCallback, useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { ApiToolsPanel } from './ApiToolsPanel';
import { McpServersPanel } from './McpServersPanel';
import { clearMcpOAuthResult, peekMcpOAuthResult } from './mcpOAuthResult';
import { ApiTool, McpServer } from '../../types';
import { Flex } from 'antd';
import { LariTabs } from '../../design-system/components/LariTabs';
import { LariLoader } from '../../design-system/components/LariLoader';
import { CloudServerOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';

type IntegrationTab = 'api' | 'mcp';

export default function IntegrationsAdminPanel({
  onNotice,
  onError,
}: {
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}) {
  // Back from the authorization server: the callback page leaves a one-shot result, and the MCP tab opens with it announced.
  const [returned] = useState(() => peekMcpOAuthResult());
  const [activeTab, setActiveTab] = useState<IntegrationTab>(returned ? 'mcp' : 'api');
  const [oauthEnabled, setOauthEnabled] = useState(false);
  const [apiTools, setApiTools] = useState<ApiTool[]>([]);
  const [mcpServers, setMcpServers] = useState<McpServer[]>([]);
  const [secretKeys, setSecretKeys] = useState<string[]>([]);
  const [isLoading, setIsLoading] = useState(true);

  const requestJson = useApiRequest();
  const loadFailure = useLoadFailure();

  useEffect(() => {
    if (!returned) return;
    onNotice(returned.message);
    clearMcpOAuthResult();
  }, [returned, onNotice]);

  const load = useCallback(async () => {
    const [tools, servers] = await Promise.all([
      requestJson('/api/admin/integrations/api-tools'),
      requestJson('/api/admin/integrations/mcp-servers'),
    ]);
    setApiTools(tools);
    setMcpServers(servers);
    // Key names only. The pickers degrade to an empty list when the secrets cannot be read.
    try {
      const keys = await requestJson('/api/admin/secrets');
      setSecretKeys(Array.isArray(keys) ? keys.filter((key): key is string => typeof key === 'string') : []);
    } catch {
      setSecretKeys([]);
    }
    // The operator switch for OAuth sign-in; the select stays hidden when the status cannot be read.
    try {
      const status = await requestJson('/api/admin/system/status') as { host?: { mcp?: { oauthEnabled?: boolean } } | null };
      setOauthEnabled(status?.host?.mcp?.oauthEnabled === true);
    } catch {
      setOauthEnabled(false);
    }
  }, [requestJson]);

  useEffect(() => {
    setIsLoading(true);
    load()
      .catch(loadFailure.fail)
      .finally(() => setIsLoading(false));
  }, [load, onError, loadFailure.attempt]);

  const updateMcpServer = useCallback((server: McpServer) => {
    setMcpServers((current) => current.map((candidate) =>
      candidate.id === server.id ? server : candidate));
  }, []);

  if (isLoading) {
    return <LariLoader variant="page" label="Loading integration catalog" />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject="Integrations" onRetry={loadFailure.retry} />;
  }

  return (
    <Flex vertical gap="middle">
      {returned && <div className="sr-only" role="status" aria-live="polite">{returned.message}</div>}
      <LariTabs
        ariaLabel="Integration views"
        activeId={activeTab}
        onChange={(id) => setActiveTab(id as IntegrationTab)}
        tabs={[
          { id: 'api', label: 'API Tools', count: apiTools.length, icon: <lariIcons.api /> },
          { id: 'mcp', label: 'MCP Servers', count: mcpServers.length, icon: <CloudServerOutlined /> },
        ]}
      />

      {activeTab === 'api' ? (
        <ApiToolsPanel
          apiTools={apiTools}
          secretKeys={secretKeys}
          onReload={load}
          onNotice={onNotice}
          onError={onError}
        />
      ) : (
        <McpServersPanel
          mcpServers={mcpServers}
          secretKeys={secretKeys}
          oauthEnabled={oauthEnabled}
          onReload={load}
          onServerUpdated={updateMcpServer}
          onNotice={onNotice}
          onError={onError}
        />
      )}
    </Flex>
  );
}






