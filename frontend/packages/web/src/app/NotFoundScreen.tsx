import React from 'react';
import { Button, Result } from 'antd';
import { LariPageHeader } from '../design-system/layouts';
import { useFrontendHost } from './frontend/frontendHostContext';
import { msg, t } from '../i18n';
import { NoAccessReason, useAccessHelp } from './NoAccessReason';

export interface NotFoundScreenProps {
  /** The URL path that did not match any registered route. */
  path: string;
  navigate: (path: string) => void;
  /** The module that owns this address when it is installed but switched off for the workspace (its label, for example "Sales"). */
  disabledModule?: string;
  /** What that module does, in one sentence (the module's `description`). */
  disabledModuleDescription?: string;
  /** Where modules are switched on; given only to a person who may do it. */
  modulesPath?: string;
  /** The page exists and is on for the workspace, but this person's role does not reach it (its label, for example "Budgets"). */
  restrictedPage?: string;
  /** The permissions the person lacks to open `restrictedPage`. */
  missingPermissions?: readonly string[];
  /** `restrictedPage` opens only with the Administrator access profile. */
  needsAdministrator?: boolean;
}

/** Shown by the application shell when the URL matches no registered route. */
export function NotFoundScreen({ path, navigate, disabledModule, disabledModuleDescription, modulesPath, restrictedPage, missingPermissions, needsAdministrator }: NotFoundScreenProps) {
  // With a landing route chosen by the host the root address is that route, not the chat.
  const host = useFrontendHost();
  const homeLabel = host.navigation?.homeLabel ?? (host.homePath ? msg('Back to home') : msg('Back to chat'));
  if (disabledModule) {
    return (
      <>
        <LariPageHeader
          title={t(disabledModule)}
          subtitle={disabledModuleDescription ? t(disabledModuleDescription) : undefined}
          primaryAction={modulesPath
            ? <Button type="primary" onClick={() => navigate(modulesPath)}>{t('Turn on in Modules')}</Button>
            : <Button type="primary" onClick={() => navigate('/')}>{t(homeLabel)}</Button>}
        />
        <ModuleOffReason name={t(disabledModule)} canTurnOn={!!modulesPath} />
      </>
    );
  }
  return (
    <>
      <LariPageHeader
        title={restrictedPage ? t(restrictedPage) : t('Page not found')}
        subtitle={restrictedPage ? undefined : <>{t('There is nothing at')} <code>{path}</code>.</>}
        primaryAction={<Button type="primary" onClick={() => navigate('/')}>{t(homeLabel)}</Button>}
      />
      {restrictedPage
        ? <NoAccessReason missingPermissions={missingPermissions} needsAdministrator={needsAdministrator} />
        : <Result status="404" subTitle={t('Check the address, or use the navigation to find what you were looking for.')} />}
    </>
  );
}

function ModuleOffReason({ name, canTurnOn }: { name: string; canTurnOn: boolean }) {
  const { administrators } = useAccessHelp();
  return (
    <Result
      status="info"
      title={t('{name} is not turned on for this workspace.', { name })}
      subTitle={canTurnOn
        ? t('Turn it on in Modules to open this page.')
        : administrators.length > 0
          ? t('Ask one of the workspace administrators to turn it on: {names}.', { names: administrators.join(', ') })
          : t('Ask an administrator of the workspace.')}
    />
  );
}

export default NotFoundScreen;
