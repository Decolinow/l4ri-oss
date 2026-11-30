import React from 'react';
import { Button, Tag, Space, Typography, Card, Tabs } from 'antd';
import { PlusOutlined, DownloadOutlined } from '@ant-design/icons';
import { LariPageHeader, LariPageContainer, LariAdminCard, LariMetricCard } from '@lari/web/ui';
import { FrontendHostProvider } from '@lari-internal/app/frontend/frontendHostContext';
import { FrontendModuleRegistry } from '@lari-internal/app/frontend/frontendModuleRegistry';
import { FrontendApplicationLayout } from '@lari-internal/app/frontend/FrontendApplicationLayout';
import LariChat from '@lari-internal/pages/ChatPage/LariChat';
import { Block, LONG } from './common';

const Dummy = () => null;
const mod = {
  id: 'admin', version: '1.0.0', label: 'Administration',
  navigationGroups: [
    { id: 'admin', label: 'Administration', order: 1, sections: [{ id: 'access', label: 'Access', order: 1 }, { id: 'ai', label: 'AI runtime', order: 2 }] },
    { id: 'content', label: 'Content', order: 2 },
  ],
  navigation: [
    { id: 'n1', label: 'Users', group: 'admin', section: 'access', routeId: 'users', icon: 'person', order: 1 },
    { id: 'n2', label: 'Security audit', group: 'admin', section: 'access', routeId: 'audit', icon: 'safety', order: 2 },
    { id: 'n3', label: 'Agents', group: 'admin', section: 'ai', routeId: 'agents', icon: 'agent', order: 1 },
    { id: 'n4', label: 'Secrets and keys', group: 'admin', section: 'ai', routeId: 'secrets', icon: 'key', order: 2 },
    { id: 'n5', label: 'Usage analytics', group: 'admin', section: 'ai', routeId: 'usage', icon: 'chart', order: 3 },
    { id: 'n6', label: 'Settings', group: 'admin', routeId: 'settings', icon: 'settings', order: 9 },
    { id: 'n7', label: 'Campaigns', group: 'content', routeId: 'campaigns', icon: 'send' },
    { id: 'n8', label: 'Calendar of very long navigation label wraps?', group: 'content', routeId: 'cal', icon: 'calendar' },
  ],
  routes: ['users', 'audit', 'agents', 'secrets', 'usage', 'settings', 'campaigns', 'cal'].map((id) => ({ id, path: `/admin/${id}`, screen: Dummy })),
} as any;
const registry = new FrontendModuleRegistry([mod]);
const ctx = { tenantId: 'demo-tenant', roles: [], permissions: [], enabledBackendModules: [] };

function Host({ path, children }: { path: string; children: React.ReactNode }) {
  return <FrontendHostProvider value={{ context: ctx, path, registry }}>{children}</FrontendHostProvider>;
}
const noop = () => {};
const Page = () => (
  <>
    <LariPageHeader eyebrow="Administration" title="Agents" subtitle="Manage the AI agents available to this tenant." status={<Tag color="green">Healthy</Tag>} extra={<Button type="primary" icon={<PlusOutlined />}>New agent</Button>} />
    <LariAdminCard eyebrow="Runtime" title="Overview" description="Page content area inside the shell.">Body</LariAdminCard>
  </>
);

export function RealChrome() {
  return (
    <Host path="/admin/agents">
      <div className="gallery-util-min-height-800px-dead2df" ><FrontendApplicationLayout moduleId="admin" navigate={noop}><Page /></FrontendApplicationLayout></div>
    </Host>
  );
}

export function PageHeaders() {
  return (
    <>
      <Block title="LariPageHeader - full (eyebrow, title, subtitle, status, extra)"><LariPageHeader eyebrow="Administration" title="Agents" subtitle="Manage the AI agents available to this tenant." status={<Tag color="green">Healthy</Tag>} extra={<Space><Button icon={<DownloadOutlined />}>Export</Button><Button type="primary" icon={<PlusOutlined />}>New agent</Button></Space>} /></Block>
      <Block title="minimal (eyebrow + title)"><LariPageHeader eyebrow="Content" title="Campaigns" /></Block>
      <Block title="subtitle only"><LariPageHeader eyebrow="Governance" title="Security audit" subtitle="Administrative events for the current tenant." /></Block>
      <Block title="status only / extra only"><LariPageHeader eyebrow="Billing" title="Usage" status={<Tag color="gold">Budget at 90%</Tag>} /><LariPageHeader eyebrow="Billing" title="Pricing" extra={<Button>Edit</Button>} /></Block>
      <Block title="long title / subtitle / many actions (wrap)"><LariPageHeader eyebrow={LONG.slice(0, 60)} title={LONG} subtitle={LONG} status={<Tag color="red">Degraded</Tag>} extra={<Space wrap>{['One', 'Two', 'Three', 'Four', 'Five'].map((x) => <Button key={x}>{x}</Button>)}<Button type="primary">Primary</Button></Space>} /></Block>
      <Block title="with breadcrumb and one primary action (secondary actions in extra)"><LariPageHeader breadcrumb={[{ label: 'Administration', path: '/admin' }, { label: 'Knowledge & AI' }, { label: 'Agents' }]} onNavigate={() => undefined} title="Agents" subtitle="Manage the AI agents available to this tenant." status={<Tag color="green">Healthy</Tag>} extra={<Button icon={<DownloadOutlined />}>Export</Button>} primaryAction={<Button type="primary" icon={<PlusOutlined />}>New agent</Button>} /></Block>
      <Block title="detail page: breadcrumb + back + tabs"><LariPageHeader breadcrumb={[{ label: 'Chat', path: '/' }, { label: 'Run trace' }]} onNavigate={() => undefined} back={{ label: 'Back to chat', onClick: () => undefined }} title="Run trace" subtitle="run-2026-11-18-0042" status={<Tag color="green">Completed</Tag>} extra={<Button>Copy trace as JSON</Button>} tabs={<Tabs size="small" defaultActiveKey="timeline" items={[{ key: 'timeline', label: 'Timeline' }, { key: 'tools', label: 'Tools' }, { key: 'raw', label: 'Raw events' }]} />} /></Block>
      <Block title="long breadcrumb and actions wrap on narrow screens"><LariPageHeader breadcrumb={[{ label: 'Administration', path: '/admin' }, { label: 'Platform setup', path: '/admin' }, { label: 'Tenant management configuration', path: '/admin' }, { label: 'Tenant detail' }]} onNavigate={() => undefined} title="Tenant detail" extra={<Space wrap><Button>Suspend</Button><Button>Export</Button></Space>} primaryAction={<Button type="primary">Save changes</Button>} /></Block>
      <Block title="LariPageContainer (shared max width and padding)"><LariPageContainer><LariPageHeader title="Page in a container" subtitle="Width capped by --lari-content-max, padding 24 desktop / 16 mobile." /></LariPageContainer></Block>
      <Block title="header in context: header + card + metrics">
        <LariPageHeader eyebrow="Administration" title="Overview" subtitle="Tenant health at a glance" extra={<Button type="primary">Refresh</Button>} />
        <div className="gallery-util-display-grid-9a39caa gallery-util-grid-template-columns-repeat-auto-fit-minmax-200px-1fr-27aac76 gallery-util-gap-16px-c73cf84" ><LariMetricCard title="Agents" value={12} /><LariMetricCard title="Users" value={87} /><LariMetricCard title="Spend" value="$412" /></div>
      </Block>
    </>
  );
}

/** The chat screen (conversation list, header, messages and composer) on the synthetic endpoints of mockAuth. */
export function ChatEmpty() {
  return <LariChat />;
}

export function ChatConversation() {
  return <LariChat initialSessionId="chat-1" />;
}
