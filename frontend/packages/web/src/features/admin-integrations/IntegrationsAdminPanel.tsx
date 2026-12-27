import React, { useCallback, useEffect, useState } from 'react';
import { useApiRequest } from '../../hooks/useApiRequest';
import { AdminLoadFailure, useLoadFailure } from '../admin/loadFailure';
import { ApiToolsPanel } from './ApiToolsPanel';
import { McpServersPanel } from './McpServersPanel';
import { PersonalTokensPanel } from './PersonalTokensPanel';
import { WebhooksPanel } from './WebhooksPanel';
import { clearMcpOAuthResult, peekMcpOAuthResult } from './mcpOAuthResult';
import { ApiTool, McpServer } from '../../types';
import { Flex, Typography } from 'antd';
import { LariTabs } from '../../design-system/components/LariTabs';
import { CloudServerOutlined, KeyOutlined, SendOutlined } from '@ant-design/icons';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { LariPageSkeleton } from '../../design-system/components/LariPageSkeleton';
import { msg, t } from '../../i18n';
import { useShowTests } from '../../utils/showTests';
import { isTestName } from '../../utils/testData';

type IntegrationTab = 'api' | 'mcp' | 'webhooks' | 'tokens';

const TAB_PURPOSE: Readonly<Record<IntegrationTab, string>> = {
  api: msg('Lets the assistants use another system through its web address.'),
  mcp: msg('Connects servers that give the assistants ready-made tools.'),
  webhooks: msg('Warns another system when something happens here.'),
  tokens: msg('Keys for a program of yours to use Lari in your name.'),
};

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
  // The tab counts agree with the lists, which keep test records out until asked for.
  const [showTests] = useShowTests();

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
    return <LariPageSkeleton label={t('Loading integration catalog')} rows={6} card />;
  }

  if (loadFailure.failure) {
    return <AdminLoadFailure error={loadFailure.failure.error} subject={t('Integrations')} onRetry={loadFailure.retry} />;
  }

  return (
    <Flex vertical gap="middle">
      {returned && <div className="sr-only" role="status" aria-live="polite">{returned.message}</div>}
      <LariTabs
        ariaLabel={t('Integration views')}
        activeId={activeTab}
        onChange={(id) => setActiveTab(id as IntegrationTab)}
        tabs={[
          { id: 'api', label: t('API Tools'), count: apiTools.filter((tool) => showTests || !isTestName(tool.name)).length, icon: <lariIcons.api aria-hidden /> },
          { id: 'mcp', label: t('MCP Servers'), count: mcpServers.filter((server) => showTests || !isTestName(server.name)).length, icon: <CloudServerOutlined aria-hidden /> },
          { id: 'webhooks', label: t('Webhooks'), icon: <SendOutlined aria-hidden /> },
          { id: 'tokens', label: t('Personal tokens'), icon: <KeyOutlined aria-hidden /> },
        ]}
      />

      <Typography.Text type="secondary">{t(TAB_PURPOSE[activeTab])}</Typography.Text>
      {activeTab === 'api' && (
        <ApiToolsPanel
          apiTools={apiTools}
          secretKeys={secretKeys}
          onReload={load}
          onNotice={onNotice}
          onError={onError}
        />
      )}
      {activeTab === 'mcp' && (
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
      {activeTab === 'webhooks' && <WebhooksPanel onNotice={onNotice} onError={onError} />}
      {activeTab === 'tokens' && <PersonalTokensPanel onNotice={onNotice} onError={onError} />}
    </Flex>
  );
}






