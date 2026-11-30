import React from 'react';
import { Button, Flex, Tag, Space, Form, Divider, Typography } from 'antd';
import { PlusOutlined, RobotOutlined, ReloadOutlined } from '@ant-design/icons';
import {
  LariPageHeader, LariFilterBar, LariDataTable, LariTableTitle, LariAdminCard, LariFormField, LariFormInput, LariFormTextarea, LariFormSelect,
  LariSettingToggle, LariMetricCard, LariLineChart, LariColumnChart, LariStackedAreaChart, LariHorizontalBarChart, LariTabs, LariAlert, LariExpandableCard, LariRepeatableFieldList, LariChoiceGroup, LariMultiSelect,
} from '@lari/web/ui';
import { rows, Row } from './common';

const noop = () => {};
export function TablePage() {
  const [s, setS] = React.useState('');
  const [st, setSt] = React.useState<string | undefined>();
  const [tab, setTab] = React.useState('all');
  const data = rows.filter((r) => (!st || r.status === st) && r.name.toLowerCase().includes(s.toLowerCase()));
  return (
    <>
      <LariPageHeader eyebrow="Administration" title="Agents" subtitle="Create, publish and retire agents." status={<Tag color="green">23 agents</Tag>} extra={<Button icon={<ReloadOutlined />}>Refresh</Button>} />
      <LariAlert tone="warning" onDismiss={noop}>Two agents exceeded their monthly budget.</LariAlert>
      <div className="gallery-util-height-16px-f91de27"  />
      <LariTabs tabs={[{ id: 'all', label: 'All', count: 23 }, { id: 'active', label: 'Active', count: 8 }, { id: 'paused', label: 'Paused', count: 8 }]} activeId={tab} onChange={setTab} />
      <LariFilterBar search={{ value: s, onChange: setS, placeholder: 'Search agents' }} select={{ value: st, onChange: setSt, placeholder: 'Status', options: [{ label: 'Active', value: 'active' }, { label: 'Paused', value: 'paused' }, { label: 'Error', value: 'error' }] }} />
      <div className="gallery-util-height-16px-f91de27"  />
      <LariDataTable getKey={(r: Row) => r.id} items={data} newLabel="New agent" onNew={noop} onEdit={noop} onDelete={noop} getSearchText={(r) => r.name}
        columns={[
          { header: 'Agent', render: (r) => <LariTableTitle icon={<RobotOutlined />} title={r.name} description={r.owner} />, sortValue: (r) => r.name, width: 300 },
          { header: 'Status', kind: 'status', render: (r) => <Tag color={r.status === 'active' ? 'green' : r.status === 'paused' ? 'gold' : 'red'}>{r.status}</Tag> },
          { header: 'Cost', kind: 'money', render: (r) => `$${r.cost.toFixed(2)}`, sortValue: (r) => r.cost },
          { header: 'Updated', kind: 'date', render: (r) => r.updated },
        ]} />
    </>
  );
}

export function SettingsPage() {
  const [t, setT] = React.useState({ a: true, b: false, c: true });
  const [perm, setPerm] = React.useState(['lari.read']);
  return (
    <div className="gallery-util-max-width-880px-385358b" >
      <LariPageHeader eyebrow="Administration" title="Settings" subtitle="Tenant-wide configuration." extra={<Space><Button>Discard</Button><Button type="primary">Save changes</Button></Space>} />
      <Flex vertical gap="large">
        <LariAdminCard eyebrow="General" title="Tenant profile" description="Identifies this tenant across the platform.">
          <Form layout="vertical">
            <LariFormField label="Display name" hint="Shown in the navigation sidebar."><LariFormInput defaultValue="Demo Workspace" /></LariFormField>
            <LariFormField label="Default model"><LariFormSelect value="gpt"><option value="gpt">GPT</option><option value="claude">Claude</option></LariFormSelect></LariFormField>
            <LariFormField label="Notes"><LariFormTextarea rows={3} /></LariFormField>
          </Form>
        </LariAdminCard>
        <LariAdminCard eyebrow="Security" title="Policies" description="Controls applied to every agent." actions={<Button size="small">Reset</Button>}>
          <Flex vertical gap="middle">
            <LariSettingToggle title="Enable audit logging" description="Record every administrative action." checked={t.a} onChange={(v) => setT({ ...t, a: v })} />
            <Divider className="gallery-util-margin-0-2a0ca83"  />
            <LariSettingToggle title="Allow external tools" description="Agents may call external HTTP tools." checked={t.b} onChange={(v) => setT({ ...t, b: v })} />
            <Divider className="gallery-util-margin-0-2a0ca83"  />
            <LariSettingToggle title="Locked by policy" description="Managed by your organisation." checked={t.c} disabled onChange={noop} />
          </Flex>
        </LariAdminCard>
        <LariAdminCard eyebrow="Access" title="Default permissions">
          <LariChoiceGroup label="Permissions" values={['lari.read', 'lari.write', 'lari.admin', 'lari.audit']} selected={perm} onChange={(v, c) => setPerm(c ? [...perm, v] : perm.filter((x) => x !== v))} />
        </LariAdminCard>
        <LariExpandableCard title="Advanced" subtitle="Rarely changed" status="Beta" defaultOpen>
          <LariRepeatableFieldList items={[{ k: 'X-Tenant', v: 'demo' }]} onChange={noop} createItem={() => ({ k: '', v: '' })} addLabel="Add header" renderItem={(it) => <Space><LariFormInput defaultValue={it.k} /><LariFormInput defaultValue={it.v} /></Space>} />
        </LariExpandableCard>
      </Flex>
    </div>
  );
}

const months = Array.from({ length: 12 }, (_, i) => `2026-${String(i + 1).padStart(2, '0')}`);
const line = months.flatMap((m, i) => [{ m, v: 40 + ((i * 17) % 35), t: 'Chat' }, { m, v: 20 + ((i * 11) % 25), t: 'API' }, { m, v: 8 + ((i * 7) % 12), t: 'Batch' }]);
export function Dashboard() {
  return (
    <>
      <LariPageHeader eyebrow="Administration" title="Usage analytics" subtitle="Last 12 months" extra={<Button type="primary">Export</Button>} />
      <div className="gallery-util-display-grid-9a39caa gallery-util-grid-template-columns-repeat-auto-fit-minmax-200px-1fr-27aac76 gallery-util-gap-16px-c73cf84 gallery-util-margin-bottom-16px-29b7980" >
        <LariMetricCard title="Requests" value="1,204,331" trend={<Tag className="gallery-util-margin-top-8px-0d69e4b" color="green" >+4.2%</Tag>} />
        <LariMetricCard title="Tokens" value="88.2M" />
        <LariMetricCard title="Spend" value="412.80" suffix="USD" trend={<Tag className="gallery-util-margin-top-8px-0d69e4b" color="red" >+12%</Tag>} />
        <LariMetricCard title="Error rate" value="0.8" suffix="%" />
      </div>
      <div className="gallery-util-display-grid-9a39caa gallery-util-grid-template-columns-repeat-auto-fit-minmax-min-380px-1-1d28015 gallery-util-gap-16px-c73cf84" >
        <LariAdminCard eyebrow="Traffic" title="Requests by channel"><LariStackedAreaChart data={line} xField="m" yField="v" seriesField="t" /></LariAdminCard>
        <LariAdminCard eyebrow="Latency" title="p95 latency (ms)"><LariLineChart data={line.filter((d) => d.t === 'Chat')} xField="m" yField="v" /></LariAdminCard>
        <LariAdminCard eyebrow="Cost" title="Spend by month"><LariColumnChart data={line.filter((d) => d.t === 'API')} xField="m" yField="v" /></LariAdminCard>
        <LariAdminCard eyebrow="Errors" title="Top failure reasons"><LariHorizontalBarChart data={[{ r: 'rate_limit', c: 90 }, { r: 'tool_timeout', c: 70 }, { r: 'policy_blocked', c: 31 }, { r: 'upstream_5xx', c: 12 }]} xField="r" yField="c" /></LariAdminCard>
      </div>
    </>
  );
}
