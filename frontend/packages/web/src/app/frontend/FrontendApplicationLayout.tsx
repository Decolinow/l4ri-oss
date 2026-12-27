import React from 'react';
import { Button, Drawer, Layout } from 'antd';
import { MenuOutlined, MoonOutlined, SunOutlined } from '@ant-design/icons';
import { FrontendNavigationSidebar } from './FrontendNavigationSidebar';
import { MobileNavigationBar, useMobileBarEntries } from './MobileNavigationBar';
import { useAuth } from '../AuthContext';
import { UserMenu } from '../UserMenu';
import { canAccessAdmin } from '../../features/admin/accessControl';
import { useLariTheme } from '../../design-system/theme';
import { useFrontendHost } from './frontendHostContext';
import { CommandPalette } from './CommandPalette';
import { usePlanAttention } from './planAttention';
import { holdsPermission, PERMISSIONS } from '../../features/admin/adminPermissions';
import { t } from '../../i18n';
import './chatNavigation.css';

const { Content, Header, Sider } = Layout;

/** The element the address's `#` fragment names, or null when there is none on the page. */
function anchorTarget(): HTMLElement | null {
  const fragment = window.location.hash.slice(1);
  if (!fragment) return null;
  try {
    return document.getElementById(decodeURIComponent(fragment));
  } catch {
    // A malformed percent-encoding names no element.
    return null;
  }
}

export function FrontendApplicationLayout({
  moduleId,
  layout,
  navigate,
  children,
}: {
  moduleId: string;
  /** Route-level override; when omitted, `core` routes are workspaces and all others are pages. */
  layout?: 'workspace' | 'page';
  navigate: (path: string) => void;
  children: React.ReactNode;
}) {
  const isWorkspaceRoute = layout ? layout === 'workspace' : moduleId === 'core';
  const { profile } = useAuth();
  const canOpenAdmin = canAccessAdmin(profile?.roles, profile?.permissions);
  const { mode, toggleMode } = useLariTheme();
  const [mobileNavigationOpen, setMobileNavigationOpen] = React.useState(false);

  const barEntries = useMobileBarEntries();
  const showBar = barEntries.length > 0;
  // The chat (a workspace) has no menu of its own to the rest of the console: the same entries stay one tap away.
  const chatNavigation = isWorkspaceRoute && showBar;

  // A page opens at its top, or at its anchor: the browser would keep the scroll position of the page the user came from.
  const { path, registry, context } = useFrontendHost();
  const watchesPlans = Boolean(registry) && holdsPermission(profile?.roles ?? [], profile?.permissions ?? [], PERMISSIONS.plansRead);
  const { holder: planNotices } = usePlanAttention(watchesPlans, path, navigate);
  const lastPath = React.useRef(path);
  React.useEffect(() => {
    if (lastPath.current === path) return;
    lastPath.current = path;
    if (isWorkspaceRoute) return;
    const anchor = anchorTarget();
    if (anchor) anchor.scrollIntoView();
    else window.scrollTo(0, 0);
  }, [isWorkspaceRoute, path]);

  return (
    <Layout hasSider={!isWorkspaceRoute} data-frontend-module={moduleId} data-layout={isWorkspaceRoute ? 'workspace' : 'page'} className={['frontend-app-shell', showBar && 'frontend-app-shell--bar', chatNavigation && 'frontend-app-shell--chat-nav'].filter(Boolean).join(' ')}>
      {planNotices}
      {(registry?.getBackgroundWatchers?.(context) ?? []).map((watcher) => <React.Fragment key={watcher.id}>{watcher.render(context, navigate)}</React.Fragment>)}
      {!isWorkspaceRoute && <CommandPalette navigate={navigate} />}
      {!isWorkspaceRoute && <a className="skip-link" href="#main-content">{t('Skip to content')}</a>}
      {/* No Sider `breakpoint`: it learns the window width only after it is drawn and then animates to it. The stylesheet
          hides the sidebar below 992 px, so it has its full width from the first paint. */}
      {!isWorkspaceRoute && (
        <Sider className="frontend-app-shell__sidebar" width={264} trigger={null}>
          <FrontendNavigationSidebar navigate={navigate} />
        </Sider>
      )}
      <Layout className="frontend-app-shell__body">
        {!isWorkspaceRoute && (
          <Header className="frontend-app-shell__header">
            <Button
              className="frontend-app-shell__mobile-nav"
              type="text"
              shape="circle"
              aria-label={t('Open application navigation')}
              aria-expanded={mobileNavigationOpen}
              icon={<MenuOutlined aria-hidden />}
              onClick={() => setMobileNavigationOpen(true)}
            />
            {/* A screen puts its own page-wide controls here (through a portal), for example the choice of what it shows. */}
            <div className="frontend-app-shell__header-slot" data-lari-header-slot="" />
            <Button
              type="text"
              shape="circle"
              aria-label={mode === 'dark' ? t('Switch to light mode') : t('Switch to dark mode')}
              icon={mode === 'dark' ? <SunOutlined aria-hidden /> : <MoonOutlined aria-hidden />}
              onClick={toggleMode}
            />
            <UserMenu
              onOpenHome={() => navigate('/')}
              onOpenPreferences={() => navigate('/preferences')}
              onOpenAdmin={canOpenAdmin ? () => navigate('/admin') : undefined}
            />
          </Header>
        )}
        <Content id="main-content" tabIndex={-1} className={isWorkspaceRoute ? 'frontend-app-shell__content frontend-app-shell__content--workspace' : 'frontend-app-shell__content'}>
          {children}
        </Content>
      </Layout>
      {showBar && <MobileNavigationBar entries={barEntries} navigate={navigate} menuOpen={mobileNavigationOpen} onOpenMenu={() => setMobileNavigationOpen(true)} />}
      {(!isWorkspaceRoute || chatNavigation) && mobileNavigationOpen && (
        <Drawer
          className="frontend-app-shell__mobile-drawer"
          title={t('Application navigation')}
          placement="left"
          size={300}
          open
          onClose={() => setMobileNavigationOpen(false)}
        >
          {/* The drawer shows the whole tree: a phone has no room to look for a group that is folded away. */}
          <FrontendNavigationSidebar
            collapseInactiveGroups={false}
            persistOpenGroups={false}
            navigate={(path) => {
              setMobileNavigationOpen(false);
              navigate(path);
            }}
          />
        </Drawer>
      )}
    </Layout>
  );
}
