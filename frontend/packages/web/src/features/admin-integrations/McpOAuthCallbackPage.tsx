import React, { useEffect, useRef, useState } from 'react';
import { Button, Result } from 'antd';
import { LariLoader } from '../../design-system/components/LariLoader';
import { useApiRequest } from '../../hooks/useApiRequest';
import type { McpOAuthStatus } from '../../types';
import { isPersonalSignIn, storeMcpOAuthResult } from './mcpOAuthResult';
import { t } from '../../i18n';

export const MCP_OAUTH_CALLBACK_PATH = '/oauth/mcp/callback';
const PANEL_PATH = '/admin/integrations';
const PERSONAL_PATH = '/preferences';

/** What the authorization server put in the address. Read once; the page never renders any of it except the error code. */
interface CallbackParameters {
  code: string | null;
  state: string | null;
  iss: string | null;
  error: string | null;
  errorDescription: string | null;
}

function readParameters(): CallbackParameters {
  const query = new URLSearchParams(window.location.search);
  return {
    code: query.get('code'),
    state: query.get('state'),
    iss: query.get('iss'),
    error: query.get('error'),
    errorDescription: query.get('error_description'),
  };
}

type Outcome = { kind: 'working' } | { kind: 'failed'; message: string };

/**
 * The return page of the OAuth sign-in (`/oauth/mcp/callback`). The administrator comes back from the authorization server
 * with their own session; the page posts what it was given to the authenticated API and goes back to the MCP servers screen.
 * An attempt is single use, so the post happens once per page load, also when React runs the effect twice. The code and the
 * state are removed from the address bar before anything else happens and are never rendered or logged.
 */
export default function McpOAuthCallbackPage({ navigate }: { navigate: (path: string) => void }) {
  const requestJson = useApiRequest();
  const [parameters] = useState(readParameters);
  const [personal] = useState(isPersonalSignIn);
  const returnPath = personal ? PERSONAL_PATH : PANEL_PATH;
  const callbackRoute = personal ? '/api/me/mcp-connections/callback' : '/api/admin/integrations/mcp-servers/oauth/callback';
  const [outcome, setOutcome] = useState<Outcome>({ kind: 'working' });
  const started = useRef(false);

  useEffect(() => {
    if (started.current) return;
    started.current = true;
    window.history.replaceState(window.history.state, document.title, MCP_OAUTH_CALLBACK_PATH);

    const body = parameters.error
      ? { error: parameters.error, errorDescription: parameters.errorDescription ?? undefined, state: parameters.state ?? '' }
      : { code: parameters.code ?? '', state: parameters.state ?? '', iss: parameters.iss ?? undefined };
    if (!parameters.error && (!parameters.code || !parameters.state)) {
      setOutcome({ kind: 'failed', message: t('The authorization server did not return a sign-in code.') });
      return;
    }

    requestJson(callbackRoute, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    })
      .then((value) => {
        const status = value as McpOAuthStatus;
        const name = status.serverName || t('The MCP server');
        if (status.status === 'Connected') {
          storeMcpOAuthResult({ message: t('{name} is connected.', { name }) });
          navigate(returnPath);
          return;
        }
        setOutcome({ kind: 'failed', message: status.lastError || t('{name} was not connected.', { name }) });
      })
      .catch((error: unknown) => {
        const fallback = parameters.error
          ? t('The authorization server refused the sign-in ({error}).', { error: parameters.error })
          : t('The connection could not be completed.');
        setOutcome({ kind: 'failed', message: error instanceof Error && error.message ? error.message : fallback });
      });
  }, [callbackRoute, navigate, parameters, requestJson, returnPath]);

  if (outcome.kind === 'failed') {
    return (
      <div className="mcp-oauth-callback" role="alert">
        <Result
          status="warning"
          title={t('The connection was not completed')}
          subTitle={outcome.message}
          extra={(
            <Button type="primary" href={returnPath} onClick={(event) => { event.preventDefault(); navigate(returnPath); }}>
              {personal ? t('Back to preferences') : t('Back to MCP servers')}
            </Button>
          )}
        />
      </div>
    );
  }

  return (
    <div className="mcp-oauth-callback">
      <LariLoader label={t('Finishing the connection')} delayMs={0} />
    </div>
  );
}
