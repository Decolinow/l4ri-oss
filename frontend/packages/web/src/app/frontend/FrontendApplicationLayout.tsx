import React from 'react';
import { Button, Drawer, Layout } from 'antd';
import { MenuOutlined, MoonOutlined, SunOutlined } from '@ant-design/icons';
import { FrontendNavigationSidebar } from './FrontendNavigationSidebar';
import { useAuth } from '../AuthContext';
import { UserMenu } from '../UserMenu';
import { canAccessAdmin } from '../../features/admin/accessControl';
import { useLariTheme } from '../../design-system/theme';

const { Content, Header, Sider } = Layout;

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

  return (
    <Layout data-frontend-module={moduleId} className="frontend-app-shell">
      {!isWorkspaceRoute && <a className="skip-link" href="#main-content">Skip to content</a>}
      {!isWorkspaceRoute && (
        <Sider
          className="frontend-app-shell__sidebar"
          width={264}
          trigger={null}
          breakpoint="lg"
          collapsedWidth={0}
        >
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
              aria-label="Open application navigation"
              aria-expanded={mobileNavigationOpen}
              icon={<MenuOutlined />}
              onClick={() => setMobileNavigationOpen(true)}
            />
            <Button
              type="text"
              shape="circle"
              aria-label={mode === 'dark' ? 'Switch to light mode' : 'Switch to dark mode'}
              icon={mode === 'dark' ? <SunOutlined /> : <MoonOutlined />}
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
      {!isWorkspaceRoute && mobileNavigationOpen && (
        <Drawer
          className="frontend-app-shell__mobile-drawer"
          title="Application navigation"
          placement="left"
          size={300}
          open
          onClose={() => setMobileNavigationOpen(false)}
        >
          <FrontendNavigationSidebar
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
