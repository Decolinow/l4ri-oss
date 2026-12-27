import React from 'react';
import { Button, Flex, Input, Tag, Space } from 'antd';
import { RobotOutlined, ApiOutlined, ArrowUpOutlined, DatabaseOutlined, SafetyOutlined, PlusOutlined, FileTextOutlined, EditOutlined, DeleteOutlined } from '@ant-design/icons';
import dayjs from 'dayjs';
import {
  LariAdminCard, LariLoader, LariEmptyState, LariAlert, LariErrorState, LariModal, AdminModalErrorProvider, LariDrawer,
  LariFormInput, LariFormTextarea, LariFormCheckbox, LariFormRadio, LariFormField, LariFormSelect, InfoTooltip,
  LariEntitySelect, LariMultiSelect, LariChoiceGroup, LariSettingToggle, LariRepeatableFieldList,
  LariDataTable, LariTableTitle, LariAuditTrailPanel, LariMetricCard, LariFilterBar, LariTabs, LariExpandableCard,
  LariCodeBlock, LariApprovalWorkflow, LariLineChart, LariColumnChart, LariStackedAreaChart, LariHorizontalBarChart,
  LariStatusTag, LariCopyChip, LariDecimalInput, LariBadgeCount, LariRowActions, LariTechnicalDetails, humanize,
} from '@lari/web/ui';
import { useLariConfirm, StatusTag } from '@lari/web/ui';
import { ToolCallView } from '@lari-internal/features/chat/ToolCallView';
import { Block, LONG, LONGWORD, rows, Row } from './common';

const noop = () => {};

export function Alerts() {
  return (
    <>
      <Block title="LariAlert - tones (error default / warning / success / info)">
        <Flex vertical gap="small">
          {(['error', 'warning', 'success', 'info'] as const).map((t) => <LariAlert key={t} tone={t}>{t} - short message</LariAlert>)}
        </Flex>
      </Block>
      <Block title="LariAlert - note with a heading (a standing explanation) and LariTechnicalDetails">
        <LariAlert tone="note" heading="Execution policy">
          Tenant, user and agent scopes compose: the most restrictive limit prevails.
          <LariTechnicalDetails>Setting: <code>Billing:Export:Enabled</code></LariTechnicalDetails>
        </LariAlert>
      </Block>
      <Block title="LariAlert - with action, dismiss, both; long text; disabled action">
        <Flex vertical gap="small">
          <LariAlert tone="warning" action={{ label: 'Retry', onClick: noop }}>With action</LariAlert>
          <LariAlert tone="info" onDismiss={noop}>With dismiss</LariAlert>
          <LariAlert tone="error" onDismiss={noop} action={{ label: 'Retry', onClick: noop }}>{LONG}</LariAlert>
          <LariAlert tone="success" action={{ label: 'Undo', onClick: noop, disabled: true }}>Disabled action</LariAlert>
          <LariAlert tone="error">{LONGWORD}{LONGWORD}</LariAlert>
        </Flex>
      </Block>
      <Block title="LariErrorState - compact (default) / with retry / custom label / long"><Flex vertical gap="small">
        <LariErrorState message="Failed to load agents." />
        <LariErrorState message="Failed to load agents." retry={noop} />
        <LariErrorState message={LONG} retry={noop} retryLabel="Try again" />
      </Flex></Block>
      <Block title="LariErrorState - page variant (with/without retry, long message)">
        <Flex gap="large" wrap>
          <div className="gallery-util-flex-1-634a28b gallery-util-min-width-0-33f2a66" ><LariErrorState variant="page" message="The service is unavailable." retry={noop} /></div>
          <div className="gallery-util-flex-1-634a28b gallery-util-min-width-0-33f2a66" ><LariErrorState variant="page" title="Access denied" message={LONG} /></div>
        </Flex>
      </Block>
      <Block title="LariEmptyState (short / long / with child action) and LariLoader (default / long label / no label-ish)">
        <Flex gap="large" wrap align="start">
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariEmptyState>No agents yet.</LariEmptyState></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariEmptyState>{LONG}</LariEmptyState></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariEmptyState><div>No documents found<br /><Button className="gallery-util-margin-top-8px-0d69e4b" type="primary" icon={<PlusOutlined />} >Upload document</Button></div></LariEmptyState></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-200px-99b2da2" ><LariLoader variant="page" delayMs={0} label="Loading agents…" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariLoader variant="page" delayMs={0} label={LONG.slice(0, 70)} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-120px-376cffd" ><LariLoader variant="page" delayMs={0} hiddenLabel="Busy" /></div>
        </Flex>
      </Block>
    </>
  );
}

export function States() {
  const causes = ['module-disabled', 'permission-denied', 'not-found', 'unavailable', 'unknown'] as const;
  return (
    <>
      <Block title="LariErrorState - every cause, panel variant (Retry only for unavailable and unknown)">
        <Flex gap="large" wrap align="start">
          {causes.map((cause) => (
            <div className="gallery-util-flex-1-1-260px-efb4e34 gallery-util-min-width-0-33f2a66 gallery-util-max-width-360px-5320e2c gallery-util-border-1px-solid-var-ant-color-border-sec-f3d5d8b gallery-util-border-radius-8px-57ba4c2" key={cause} >
              <LariErrorState cause={cause} subject={cause === 'module-disabled' ? 'Knowledge' : cause === 'permission-denied' ? 'Budgets' : undefined} retry={noop} />
            </div>
          ))}
        </Flex>
      </Block>
      <Block title="LariErrorState - technical details (closed by default) with message, detail and trace id">
        <Flex gap="large" wrap align="start">
          <div className="gallery-util-flex-1-1-320px-031cedb gallery-util-min-width-0-33f2a66 gallery-util-max-width-420px-41d8433" >
            <LariErrorState cause="unavailable" message="Failed to fetch" detail="GET /api/admin/users returned no response." traceId="00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01" retry={noop} />
          </div>
          <div className="gallery-util-flex-1-1-320px-031cedb gallery-util-min-width-0-33f2a66 gallery-util-max-width-420px-41d8433" >
            <LariErrorState cause="unknown" message="The name is already in use." retry={noop} />
          </div>
        </Flex>
      </Block>
      <Block title="LariErrorState - compact variant per cause">
        <Flex vertical gap="small">
          {causes.map((cause) => <LariErrorState key={cause} cause={cause} variant="compact" retry={noop} traceId="4bf92f35" />)}
        </Flex>
      </Block>
      <Block title="LariErrorState - page variant with a cause">
        <div className="gallery-util-max-width-520px-acb48b4" ><LariErrorState cause="not-found" variant="page" subject="This agent" /></div>
      </Block>
      <Block title="LariEmptyState - title, description and action (button, link), children only (old usage)">
        <Flex gap="large" wrap align="start">
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariEmptyState title="No agents yet" description="Create an agent to start a conversation." action={{ label: 'Create agent', onClick: noop }} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariEmptyState title="No usage data" description="Usage appears after the first run." action={{ label: 'Open settings', href: '#settings' }} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-280px-20af1c2" ><LariEmptyState>No agents yet.</LariEmptyState></div>
        </Flex>
      </Block>
      <Block title="Old usage: LariErrorState message / retry / page variant (unchanged)">
        <Flex vertical gap="small">
          <LariErrorState message="Failed to load agents." retry={noop} />
          <LariErrorState variant="page" title="Access denied" message="You cannot open this page." />
        </Flex>
      </Block>
    </>
  );
}

export function Status() {
  const statuses = ["Active", "Enabled", "Ready", "Completed", "Running", "Pending", "Queued", "Degraded", "Paused", "NeedsReview", "Failed", "Error", "Blocked", "Disabled", "NotDiscovered", "Tenant"];
  const raw = ["NotDiscovered", "EnvironmentVariable", "RecencyImportance", "pending_approval", "disabled-by-error", "RAGCollection", "McpServer", "BaseUrl", "3f2b8c1e-5a4d-4c6e-9b7a-1d2e3f4a5b6c", "Already readable text"];
  return (
    <>
      <Block title="LariStatusTag - one tone per status key (success / info / warning / error / neutral)">
        <Flex gap="small" wrap>{statuses.map((s) => <LariStatusTag key={s} status={s} />)}</Flex>
      </Block>
      <Block title="LariStatusTag - explicit tone, toneMap and labels overrides, icon">
        <Flex gap="small" wrap>
          <LariStatusTag status="Draft" tone="info" />
          <LariStatusTag status="InReview" toneMap={{ InReview: "warning", Paid: "success" }} />
          <LariStatusTag status="Paid" toneMap={{ InReview: "warning", Paid: "success" }} />
          <LariStatusTag status="RecencyImportance" labels={{ RecencyImportance: "Recency + importance" }} />
          <LariStatusTag status="Failed" icon={<SafetyOutlined />} />
          <LariStatusTag status={LONG.slice(0, 60)} />
        </Flex>
      </Block>
      <Block title="StatusTag (registry) - Stale (warning, transient) and Expired (error, needs action) never share a colour">
        <Flex gap="small" wrap>{['Stale', 'Expired', 'Revoked', 'Suspended', 'Active'].map((s) => <StatusTag key={s} status={s} />)}</Flex>
      </Block>
      <Block title="humanize - identifiers become readable text; GUIDs and sentences pass through">
        <Flex vertical gap="small">{raw.map((v) => <span key={v}><code>{v}</code> to {humanize(v)}</span>)}</Flex>
      </Block>
      <Block title="LariBadgeCount - small / three digits / overflow (default 99, custom 9) / zero / expandable card header">
        <Flex gap="small" wrap align="center">
          <LariBadgeCount count={7} /><LariBadgeCount count={99} /><LariBadgeCount count={120} /><LariBadgeCount count={25} overflow={9} /><LariBadgeCount count={0} />
        </Flex>
        <div className="gallery-util-max-width-560px-6a9c853 gallery-util-margin-top-12px-4bb9003" ><LariExpandableCard title="Documents" subtitle="Collection" status="Active" badge={128}>Body</LariExpandableCard></div>
      </Block>
    </>
  );
}

export function Cards() {
  const [open, setOpen] = React.useState(true);
  return (
    <>
      <Block title="LariAdminCard - full / no eyebrow / no heading / actions / size small / long text / empty children">
        <Flex gap="middle" wrap align="start">
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-380px-2c40d1a" ><LariAdminCard eyebrow="Governance" title="Retention policy" description="Controls how long conversation data is stored." actions={<Button size="small">Edit</Button>}><p className="gallery-util-margin-0-2a0ca83" >Body content</p></LariAdminCard></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-380px-2c40d1a" ><LariAdminCard title="Title only" description="Description only under heading"><Input placeholder="Child input" /></LariAdminCard></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-380px-2c40d1a" ><LariAdminCard description="No heading, description only">Child</LariAdminCard></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-380px-2c40d1a" ><LariAdminCard size="small" eyebrow="Small" title="Small card" actions={<Button type="primary" size="small">Save</Button>}>Body</LariAdminCard></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-380px-2c40d1a" ><LariAdminCard eyebrow={LONG.slice(0, 80)} title={LONG} description={LONG} actions={<Space><Button size="small">A</Button><Button size="small" type="primary">B</Button></Space>}>Long header</LariAdminCard></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-380px-2c40d1a" ><LariAdminCard eyebrow="Empty" title="No children" /></div>
        </Flex>
      </Block>
      <Block title="LariMetricCard - default / icon / trend / suffix / long title / large value / string">
        <Flex gap="middle" wrap>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-220px-cc37ecf" ><LariMetricCard title="Active agents" value={42} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-220px-cc37ecf" ><LariMetricCard title="Spend" value="1,284.50" icon={<ApiOutlined />} suffix="USD" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-220px-cc37ecf" ><LariMetricCard title="Latency p95" value={812} suffix="ms" trend={<Tag className="gallery-util-margin-top-8px-0d69e4b" color="green" ><ArrowUpOutlined /> 4.2%</Tag>} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-220px-cc37ecf" ><LariMetricCard title={LONG.slice(0, 70)} value={1234567890} icon={<DatabaseOutlined />} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-220px-cc37ecf" ><LariMetricCard title="Status" value="Healthy" icon={<SafetyOutlined />} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-220px-cc37ecf" ><LariMetricCard title="Empty" value="-" /></div>
        </Flex>
      </Block>
      <Block title="LariExpandableCard - collapsed / open / full header (icon, subtitle, status, badge, extra) / long">
        <Flex className="gallery-util-max-width-760px-c06a247" vertical gap="small" >
          <LariExpandableCard title="Collapsed card">Hidden body</LariExpandableCard>
          <LariExpandableCard defaultOpen title="Open card" subtitle="With subtitle">Body content visible</LariExpandableCard>
          <LariExpandableCard open={open} onOpenChange={setOpen} icon={<RobotOutlined />} title="Support agent" subtitle="v12 - gpt-5" status="Active" badge="3 tools" extra={<Button size="small" type="link">Configure</Button>}>
            <p>Expanded body with details.</p>
          </LariExpandableCard>
          <LariExpandableCard defaultOpen icon={<FileTextOutlined />} title={LONG} subtitle={LONG} status="Long status label here" badge="999+" extra={<Button size="small">Action</Button>}>{LONG}</LariExpandableCard>
        </Flex>
      </Block>
      <Block title="LariTableTitle - icon+desc / title only / long (ellipsis, in 260px) / no icon">
        <Flex gap="large" wrap>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariTableTitle icon={<RobotOutlined />} title="Support agent" description="Answers tier-1 tickets" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariTableTitle title="Title only" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariTableTitle icon={<ApiOutlined />} title={LONG} description={LONG} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariTableTitle title="No icon" description="With description" /></div>
        </Flex>
      </Block>
      <Block title="LariCodeBlock - default / with label / long lines / empty">
        <Flex className="gallery-util-max-width-720px-759612d" vertical gap="small" >
          <LariCodeBlock code={'curl -X POST https://api.example.com/v1/agents \\\n  -H "Authorization: Bearer $TOKEN"'} />
          <LariCodeBlock label="request.json" code={JSON.stringify({ tenant: 'demo-tenant', agent: 'support', params: { temperature: 0.2 } }, null, 2)} />
          <LariCodeBlock label="Long line" code={'const veryLongLine = ' + JSON.stringify(LONG + LONG)} />
          <LariCodeBlock label="Empty" code="" />
        </Flex>
      </Block>
    </>
  );
}

export function FormsC() {
  const [v, setV] = React.useState({ name: 'Support agent', ent: 'b', multi: ['alpha', 'beta'], cb: true, rad: true, tog: true });
  const [params, setParams] = React.useState([{ k: 'Authorization', v: 'Bearer ***' }, { k: 'X-Tenant', v: 'demo-tenant' }]);
  const [choice, setChoice] = React.useState(['lari.read', 'lari.write']);
  const ents = [{ id: 'a', n: 'Agent Alpha' }, { id: 'b', n: 'Agent Beta' }, { id: 'c', n: LONG.slice(0, 80) }];
  const perms = ['lari.read', 'lari.write', 'lari.admin', 'lari.audit', 'lari.billing', 'lari.rag', 'lari.skills'];
  const manyPerms = Array.from({ length: 24 }, (_, i) => `lari.permission-${i + 1}`);
  const multiOpts = ['alpha', 'beta', 'gamma', 'delta', LONG.slice(0, 60)].map((x) => ({ value: x, label: x }));
  return (
    <>
      <Block title="LariFormField + LariFormInput / Textarea / Select - default, hint, long label, disabled, filled">
        <Flex gap="large" wrap align="start">
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-340px-c3f3cb5" >
            <LariFormField label="Name" hint="Visible in the agent list"><LariFormInput value={v.name} onChange={(e) => setV({ ...v, name: e.target.value })} placeholder="Agent name" /></LariFormField>
            <LariFormField label="Empty"><LariFormInput placeholder="Placeholder text" /></LariFormField>
            <LariFormField label="Disabled"><LariFormInput disabled value="Disabled value" /></LariFormField>
            <LariFormField label={LONG} hint={LONG}><LariFormInput value={LONGWORD} readOnly /></LariFormField>
          </div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-340px-c3f3cb5" >
            <LariFormField label="Description"><LariFormTextarea rows={3} placeholder="Describe the agent" /></LariFormField>
            <LariFormField label="Provider (LariFormSelect, children options)"><LariFormSelect value="" placeholder="Select provider"><option value="">Select provider</option><option value="oa">OpenAI</option><option value="an">Anthropic</option></LariFormSelect></LariFormField>
            <LariFormField label="Provider (selected)"><LariFormSelect value="an"><option value="oa">OpenAI</option><option value="an">Anthropic</option></LariFormSelect></LariFormField>
            <LariFormField label="Provider (disabled)"><LariFormSelect disabled value="an"><option value="an">Anthropic</option></LariFormSelect></LariFormField>
            <LariFormField label="With InfoTooltip"><Flex align="center" gap="small"><LariFormInput placeholder="Timeout (s)" /><InfoTooltip text="Maximum seconds before the request is aborted." /></Flex></LariFormField>
          </div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" >
            <Space orientation="vertical">
              <LariFormCheckbox checked={v.cb} onChange={(e) => setV({ ...v, cb: e.target.checked })}>Enabled</LariFormCheckbox>
              <LariFormCheckbox checked={false}>Not enabled</LariFormCheckbox>
              <LariFormCheckbox disabled checked>Disabled</LariFormCheckbox>
              <LariFormRadio checked={v.rad}>Selected option</LariFormRadio>
              <LariFormRadio checked={false}>Other option</LariFormRadio>
              <LariFormRadio disabled checked>Disabled option</LariFormRadio>
            </Space>
          </div>
        </Flex>
      </Block>
      <Block title="LariEntitySelect - default / includeAll / empty (auto-disabled) / long option / allowClear">
        <Flex gap="large" wrap>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariEntitySelect items={ents} getKey={(e) => e.id} getLabel={(e) => e.n} value={v.ent} onChange={(e) => setV({ ...v, ent: e.target.value })} aria-label="Entity" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariEntitySelect items={ents} getKey={(e) => e.id} getLabel={(e) => e.n} includeAll allLabel="All agents" value="" aria-label="All" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariEntitySelect items={ents} getKey={(e) => e.id} getLabel={(e) => e.n} placeholder="Choose agent" aria-label="Placeholder" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariEntitySelect items={[] as typeof ents} getKey={(e) => e.id} getLabel={(e) => e.n} aria-label="Empty" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariEntitySelect items={ents} getKey={(e) => e.id} getLabel={(e) => e.n} value="c" aria-label="Long" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-260px-368742b" ><LariEntitySelect items={ents} getKey={(e) => e.id} getLabel={(e) => e.n} value="a" disabled aria-label="Disabled" /></div>
        </Flex>
      </Block>
      <Block title="LariMultiSelect - default / empty / long chips / custom values (tags) / disabled / no options">
        <Flex gap="large" wrap>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariMultiSelect aria-label="m1" options={multiOpts} value={v.multi} onChange={(m) => setV({ ...v, multi: m })} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariMultiSelect aria-label="m2" options={multiOpts} value={[]} onChange={noop} placeholder="Select options" /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariMultiSelect aria-label="m3" options={multiOpts} value={multiOpts.map((o) => o.value)} onChange={noop} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariMultiSelect aria-label="m4" allowCustomValues options={multiOpts} value={['custom-one', 'alpha']} onChange={noop} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariMultiSelect aria-label="m5" disabled options={multiOpts} value={['alpha']} onChange={noop} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariMultiSelect aria-label="m6" options={[]} value={[]} onChange={noop} /></div>
        </Flex>
      </Block>
      <Block title="LariChoiceGroup - checkbox group / searchable / many items / disabled">
        <Flex gap="large" wrap align="start">
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-320px-4e15a39" ><LariChoiceGroup label="Permissions" values={perms} selected={choice} onChange={(val, c) => setChoice(c ? [...choice, val] : choice.filter((x) => x !== val))} labels={{ 'lari.read': 'lari.Read data' }} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-320px-4e15a39" ><LariChoiceGroup searchable label="Permissions (searchable)" values={perms} selected={choice} onChange={(val, c) => setChoice(c ? [...choice, val] : choice.filter((x) => x !== val))} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-320px-4e15a39" ><LariChoiceGroup disabled label="Permissions (disabled)" values={perms} selected={choice} onChange={noop} /></div>
          <div className="gallery-util-width-100-16000cc gallery-util-max-width-520px-acb48b4" ><LariChoiceGroup label="Many permissions (24)" values={manyPerms} selected={manyPerms.slice(0, 5)} onChange={noop} /></div>
        </Flex>
      </Block>
      <Block title="LariSettingToggle - on / off / disabled / long text">
        <Flex className="gallery-util-max-width-560px-6a9c853" vertical gap="middle" >
          <LariSettingToggle title="Enable audit logging" description="Record every administrative action." checked onChange={noop} />
          <LariSettingToggle title="Allow external tools" description="Agents may call external HTTP tools." checked={false} onChange={noop} />
          <LariSettingToggle title="Locked by policy" description="Managed by your organisation." checked disabled onChange={noop} />
          <LariSettingToggle title={LONG} description={LONG} checked onChange={noop} />
        </Flex>
      </Block>
      <Block title="LariCopyChip and LariDecimalInput - an id with a copy control, a decimal that follows the tenant locale">
        <Flex className="gallery-util-max-width-560px-6a9c853" vertical gap="middle" >
          <LariCopyChip value="lari.tools.execute.web_search" label="tool id" />
          <LariFormField label="Price per 1M tokens"><LariDecimalInput value="0.5" onValueChange={noop} /></LariFormField>
        </Flex>
      </Block>
      <Block title="LariRepeatableFieldList - 2 items / empty / many (8) / long values">
        <Flex gap="large" wrap align="start">
          {[params, [], Array.from({ length: 8 }, (_, i) => ({ k: `Header-${i}`, v: `value-${i}` })), [{ k: LONGWORD, v: LONG }]].map((items, idx) => (
            <div className="gallery-util-width-440px-06c5ccd" key={idx} >
              <LariRepeatableFieldList items={items} onChange={idx === 0 ? setParams : noop} createItem={() => ({ k: '', v: '' })} addLabel="Add header"
                renderItem={(it, _i, update) => <Space><Input placeholder="Key" value={it.k} onChange={(e) => update({ k: e.target.value })} /><Input placeholder="Value" value={it.v} onChange={(e) => update({ v: e.target.value })} /></Space>} />
            </div>
          ))}
        </Flex>
      </Block>
    </>
  );
}

const cols = [
  { header: 'Name', key: 'name', render: (r: Row) => <LariTableTitle icon={<RobotOutlined />} title={r.name} description={r.owner} />, sortValue: (r: Row) => r.name, width: 280 },
  { header: 'Status', key: 'status', render: (r: Row) => <Tag color={r.status === 'active' ? 'green' : r.status === 'paused' ? 'gold' : 'red'}>{r.status}</Tag>, sortValue: (r: Row) => r.status },
  { header: 'Cost (USD)', key: 'cost', align: 'right' as const, render: (r: Row) => r.cost.toFixed(2), sortValue: (r: Row) => r.cost },
  { header: 'Updated', key: 'updated', render: (r: Row) => r.updated },
];
const tableProps = { getKey: (r: Row) => r.id, columns: cols, getSearchText: (r: Row) => `${r.name} ${r.owner}` };
export function Tables() {
  return (
    <>
      <Block title="LariDataTable - full (search, new, edit/delete, sortable, pagination 8/page, 23 items, active row)">
        <LariDataTable {...tableProps} items={rows} newLabel="New agent" onNew={noop} onEdit={noop} onDelete={noop} isActive={(r) => r.id === 'r1'} searchPlaceholder="Search agents…" />
      </Block>
      <Block title="LariDataTable - read-only (items+columns only), few rows"><LariDataTable getKey={tableProps.getKey} columns={cols} items={rows.slice(0, 3)} /></Block>
      <Block title="LariDataTable - empty (default) / custom emptyState / loading / canCreate=false"><Flex vertical gap="large">
        <LariDataTable {...tableProps} items={[]} newLabel="New agent" onNew={noop} />
        <LariDataTable {...tableProps} items={[]} emptyState={<LariEmptyState>No agents yet. Create your first agent.</LariEmptyState>} newLabel="New agent" onNew={noop} />
        <LariDataTable {...tableProps} items={rows.slice(0, 3)} loading />
        <LariDataTable {...tableProps} items={rows.slice(0, 3)} newLabel="New agent" onNew={noop} canCreate={false} onSelect={noop} />
      </Flex></Block>
      <Block title="LariDataTable - disabled edit/delete per row via canEdit/canDelete + long text row (rows 4,6 have long text)">
        <LariDataTable {...tableProps} items={rows.slice(0, 8)} onEdit={noop} onDelete={noop} canEdit={(r) => r.status !== 'paused'} canDelete={(r) => r.status === 'error'} />
      </Block>
    </>
  );
}

export function RowActions() {
  const archive = () => [{ key: 'archive', label: 'Archive', onClick: noop }, { key: 'duplicate', label: 'Duplicate', onClick: noop }];
  return (
    <>
      <Block title="LariRowActions - edit inline, delete always in the More actions menu (it confirms and names the item)">
        <Flex vertical gap="small">
          <LariRowActions rowLabel="Support triage" actions={[
            { key: 'edit', label: 'Edit', icon: <EditOutlined />, onClick: noop },
            { key: 'delete', label: 'Delete', icon: <DeleteOutlined />, danger: true, onClick: noop, confirm: { title: 'Delete Support triage?', description: 'Runs that used this agent keep their history. This cannot be undone.', okText: 'Delete agent' } },
          ]} />
          <LariRowActions rowLabel="Billing" actions={[
            { key: 'edit', label: 'Edit', onClick: noop },
            { key: 'delete', label: 'Delete', danger: true, onClick: noop },
          ]} />
        </Flex>
      </Block>
      <Block title="LariRowActions - a decision keeps both choices inline with labels (keepInline, showLabel)">
        <LariRowActions rowLabel="send_email" max={3} actions={[
          { key: 'approve', label: 'Approve', primary: true, showLabel: true, onClick: noop },
          { key: 'deny', label: 'Deny', danger: true, keepInline: true, showLabel: true, onClick: noop },
          { key: 'chat', label: 'Open chat', onClick: noop },
        ]} />
      </Block>
      <Block title="LariRowActions - overflow menu (primary inline, rest under More actions, danger last) and disabled with a reason">
        <Flex vertical gap="small">
          <LariRowActions rowLabel="Support triage" actions={[
            { key: 'edit', label: 'Edit', icon: <EditOutlined />, primary: true, onClick: noop },
            { key: 'archive', label: 'Archive', onClick: noop },
            { key: 'duplicate', label: 'Duplicate', onClick: noop },
            { key: 'delete', label: 'Delete', danger: true, onClick: noop },
          ]} />
          <LariRowActions rowLabel="Built-in summarizer" actions={[
            { key: 'edit', label: 'Edit', icon: <EditOutlined />, disabled: true, disabledReason: 'Built-in items cannot be edited', onClick: noop },
            { key: 'delete', label: 'Delete', icon: <DeleteOutlined />, danger: true, disabled: true, disabledReason: 'Built-in items cannot be deleted', onClick: noop },
          ]} />
        </Flex>
      </Block>
      <Block title="LariDataTable - rowActions (custom actions with Edit/Delete; three actions overflow into the menu)">
        <LariDataTable {...tableProps} items={rows.slice(0, 5)} getRowLabel={(r) => r.name} onEdit={noop} onDelete={noop} rowActions={archive} />
      </Block>
    </>
  );
}

export function FilterTabs() {
  const [s, setS] = React.useState('');
  const [sel, setSel] = React.useState<string | undefined>();
  const [tab, setTab] = React.useState('overview');
  const [range, setRange] = React.useState<any>(null);
  const tabs = [{ id: 'overview', label: 'Overview', icon: <RobotOutlined /> }, { id: 'runs', label: 'Runs', count: 128 }, { id: 'settings', label: 'Settings' }, { id: 'zero', label: 'Alerts', count: 0 }];
  return (
    <>
      <Block title="LariFilterBar - empty / populated / all slots + custom children / mobile wrap">
        <Flex vertical gap="middle">
          <LariFilterBar search={{ value: s, onChange: setS, placeholder: 'Search agents' }} />
          <LariFilterBar search={{ value: 'support', onChange: setS }} select={{ value: 'active', onChange: setSel, options: [{ label: 'Active', value: 'active' }, { label: 'Paused', value: 'paused' }] }} />
          <LariFilterBar search={{ value: s, onChange: setS, placeholder: 'Search runs' }} select={{ value: sel, onChange: setSel, placeholder: 'Status', options: [{ label: 'Active', value: 'active' }, { label: 'Paused', value: 'paused' }] }} dateRange={{ value: range, onChange: setRange, placeholder: ['From', 'To'] }}>
            <Button type="primary">Apply</Button><Button>Reset</Button>
          </LariFilterBar>
          <LariFilterBar dateRange={{ value: [dayjs('2026-11-01'), dayjs('2026-11-17')], onChange: setRange }} />
        </Flex>
      </Block>
      <Block title="LariTabs - icon / counts (0 and >0) / many tabs overflow / single tab">
        <LariTabs tabs={tabs} activeId={tab} onChange={setTab} />
        <LariTabs tabs={Array.from({ length: 16 }, (_, i) => ({ id: `t${i}`, label: `Section number ${i + 1}`, count: i }))} activeId="t2" onChange={noop} />
        <LariTabs tabs={[{ id: 'one', label: 'Only tab' }]} activeId="one" onChange={noop} />
      </Block>
      <Block title="LariApprovalWorkflow - pending / approved / completed / busy / custom labels / with child / no handlers">
        <Flex gap="large" wrap align="start">
          {[
            { status: 'Pending review', props: { onApprove: noop } },
            { status: 'Approved', props: { approved: true, onComplete: noop } },
            { status: 'Published', props: { approved: true, completed: true } },
            { status: 'Busy', props: { onApprove: noop, busy: true } },
            { status: 'Custom labels', props: { approved: true, onComplete: noop, completeLabel: 'Release to production', approveLabel: 'Sign off' } },
            { status: LONG.slice(0, 60), props: { onApprove: noop }, child: <Tag>Extra child tag</Tag> },
            { status: 'No handlers', props: {} },
          ].map((x, i) => <div className="gallery-util-width-380px-13389b2 gallery-util-max-width-100-415b4ee" key={i} ><LariApprovalWorkflow status={x.status} {...(x.props as any)}>{(x as any).child}</LariApprovalWorkflow></div>)}
        </Flex>
      </Block>
    </>
  );
}

export function Audit() {
  const [f, setF] = React.useState('');
  const [limit, setLimit] = React.useState(100);
  type E = { id: string; at: string; actor: string; action: string; target: string };
  const entries: E[] = Array.from({ length: 30 }, (_, i) => ({ id: `e${i}`, at: `2026-11-1${i % 8} 0${i % 9}:1${i % 6}`, actor: ['ada.admin', 'ben.kim'][i % 2], action: ['agent.update', 'user.create', 'secret.rotate'][i % 3], target: i === 4 ? LONG : `resource-${i}` }));
  const columns = [{ header: 'Time', render: (e: E) => e.at }, { header: 'Actor', render: (e: E) => e.actor }, { header: 'Action', render: (e: E) => <Tag>{e.action}</Tag> }, { header: 'Target', render: (e: E) => e.target }];
  return (
    <Flex vertical gap="large">
      <Block title="LariAuditTrailPanel - populated (30 entries, 25/page)"><LariAuditTrailPanel icon={<SafetyOutlined />} title="Security audit" description="Administrative events for the current tenant." isRefreshing={false} onRefresh={noop} userIdFilter={f} onUserIdFilterChange={setF} onFilterBlur={noop} limit={limit} onLimitChange={setLimit} entries={entries} columns={columns} /></Block>
      <Block title="LariAuditTrailPanel - empty + refreshing"><LariAuditTrailPanel icon={<SafetyOutlined />} title="Security audit" description={LONG} isRefreshing onRefresh={noop} userIdFilter="user-123" onUserIdFilterChange={noop} onFilterBlur={noop} limit={50} onLimitChange={noop} entries={[]} columns={columns} /></Block>
    </Flex>
  );
}

const cd = Array.from({ length: 12 }, (_, i) => ({ month: `2026-${String(i + 1).padStart(2, '0')}`, value: 20 + ((i * 37) % 60), type: i % 2 ? 'Chat' : 'API' }));
const cd2 = cd.flatMap((d) => [{ ...d, type: 'Chat' }, { month: d.month, value: d.value / 2 + 5, type: 'API' }, { month: d.month, value: d.value / 3 + 2, type: 'Batch' }]);
const cats = ['rate_limit_exceeded', 'tool_timeout', 'policy_blocked', 'invalid_input', 'upstream_5xx', 'auth_expired', LONGWORD.slice(0, 40)].map((c, i) => ({ reason: c, count: 120 - i * 14 }));
export function Charts() {
  return (
    <Flex gap="large" wrap>
      <Block title="LariLineChart (single series)"><div className="gallery-util-width-100-16000cc gallery-util-max-width-620px-be6686c" ><LariLineChart data={cd} xField="month" yField="value" /></div></Block>
      <Block title="LariLineChart (seriesField, 3 series)"><div className="gallery-util-width-100-16000cc gallery-util-max-width-620px-be6686c" ><LariLineChart data={cd2} xField="month" yField="value" seriesField="type" /></div></Block>
      <Block title="LariColumnChart"><div className="gallery-util-width-100-16000cc gallery-util-max-width-620px-be6686c" ><LariColumnChart data={cd} xField="month" yField="value" /></div></Block>
      <Block title="LariStackedAreaChart"><div className="gallery-util-width-100-16000cc gallery-util-max-width-620px-be6686c" ><LariStackedAreaChart data={cd2} xField="month" yField="value" seriesField="type" /></div></Block>
      <Block title="LariHorizontalBarChart (long labels)"><div className="gallery-util-width-100-16000cc gallery-util-max-width-620px-be6686c" ><LariHorizontalBarChart data={cats} xField="reason" yField="count" /></div></Block>
      <Block title="LariLineChart - empty data / 1 point"><Flex gap="large"><div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariLineChart data={[]} xField="month" yField="value" height={180} /></div><div className="gallery-util-width-100-16000cc gallery-util-max-width-300px-c26114f" ><LariLineChart data={[cd[0]]} xField="month" yField="value" height={180} /></div></Flex></Block>
    </Flex>
  );
}

export const ModalDefault = () => <LariModal title="Edit agent" icon={<RobotOutlined />} subtitle="Changes apply to new conversations only." onClose={noop} footer={<Space><Button>Cancel</Button><Button type="primary">Save</Button></Space>}><LariFormField label="Name"><LariFormInput defaultValue="Support agent" /></LariFormField><LariFormField label="Description"><LariFormTextarea rows={3} /></LariFormField></LariModal>;
export const ModalWideError = () => <LariModal wide title="Create integration (wide, form-local error)" error="The endpoint rejected the request: 409 conflict." onClose={noop} footer={<Space><Button>Cancel</Button><Button type="primary" disabled>Create</Button></Space>}><Flex gap="middle"><div className="gallery-util-flex-1-634a28b" ><LariFormField label="Name"><LariFormInput /></LariFormField></div><div className="gallery-util-flex-1-634a28b" ><LariFormField label="Provider"><LariFormSelect value=""><option value="">Select</option><option value="a">A</option></LariFormSelect></LariFormField></div></Flex></LariModal>;
export const ModalContextError = () => <AdminModalErrorProvider error="Tenant quota exceeded (page-level error shown inside modal)." onClear={noop}><LariModal title={LONG} onClose={noop}>Body with long title; no footer (footer=null default).</LariModal></AdminModalErrorProvider>;
export function Confirm() {
  const { confirm } = useLariConfirm();
  React.useEffect(() => { void confirm('Delete agent "Support agent"? This cannot be undone.', { title: 'Delete agent' }); }, []);
  return <div className="gallery-util-opacity-0-6-31127fe" >useLariConfirm dialog opened on load (danger confirm).</div>;
}
export function ConfirmSafe() {
  const { confirm } = useLariConfirm();
  React.useEffect(() => { void confirm('Publish version 12 to production?', { title: 'Publish', confirmLabel: 'Publish', cancelLabel: 'Not now', danger: false }); }, []);
  return <div className="gallery-util-opacity-0-6-31127fe" >useLariConfirm with danger=false.</div>;
}
export const DrawerDefault = () => <LariDrawer title="Edit document" onClose={noop} footer={<Space><Button>Cancel</Button><Button type="primary">Save</Button></Space>}><LariFormField label="Title"><LariFormInput defaultValue="Refund policy" /></LariFormField><LariFormField label="Content"><LariFormTextarea rows={10} defaultValue={LONG} /></LariFormField></LariDrawer>;
export const DrawerWide = () => <LariDrawer title={LONG} width={720} onClose={noop}><LariCodeBlock label="payload" code={JSON.stringify({ a: 1, b: [1, 2, 3], c: LONG }, null, 2)} /></LariDrawer>;

type Campaign = { id: string; name: string; goal: string; status: string; budget: number; start: string; channels: string; fingerprint: string };
const campaigns: Campaign[] = [
  { id: 'c1', name: 'Spring launch', goal: 'Reach new buyers in the first quarter with a short, paid campaign.', status: 'Active', budget: 12000, start: '2027-01-12', channels: 'Email, Search', fingerprint: '3f2a9c4e-61b7-4d0a-9e2f-7c1d5a8b0e44' },
  { id: 'c2', name: LONG, goal: LONGWORD, status: 'PendingApproval', budget: 123456789, start: '2027-03-01', channels: 'Social, Search, Email, Display, Video', fingerprint: '11111111-2222-3333-4444-555555555555' },
  { id: 'c3', name: 'Winter retargeting', goal: 'Bring back visitors who did not finish checkout.', status: 'Paused', budget: 4300, start: '2027-02-10', channels: 'Search', fingerprint: 'ab12' },
  { id: 'c4', name: LONGWORD, goal: 'A word with no spaces for a title.', status: 'Draft', budget: 800, start: '2027-04-02', channels: 'Social', fingerprint: 'cd34' },
];

const campaignColumns = [
  { header: 'Campaign', render: (c: Campaign) => c.name, sortValue: (c: Campaign) => c.name },
  { header: 'Status', render: (c: Campaign) => <LariStatusTag status={c.status} /> },
  { header: 'Budget', kind: 'money' as const, render: (c: Campaign) => `R$ ${c.budget.toLocaleString('en-US')}`, sortValue: (c: Campaign) => c.budget },
  { header: 'Start', kind: 'date' as const, render: (c: Campaign) => c.start, sortValue: (c: Campaign) => c.start },
  { header: 'Channels', render: (c: Campaign) => c.channels },
];

type Flow = { id: string; period: string; result: number; balance: number; revenue: number; expense: number; entries: number; closed: string };
const flows: Flow[] = Array.from({ length: 5 }, (_, i) => ({
  id: `f${i}`, period: `2027-0${i + 1}`, result: 123456789 - i * 1000, balance: -98765432 + i * 7, revenue: 250000000 + i, expense: 126543211 + i, entries: 12 + i, closed: `2027-0${i + 1}-28 23:59`,
}));
const flowColumns = [
  { header: 'Period', render: (f: Flow) => f.period, sortValue: (f: Flow) => f.period },
  { header: 'Result', kind: 'money' as const, priority: 1 as const, render: (f: Flow) => `R$ ${f.result.toLocaleString('en-US')}`, sortValue: (f: Flow) => f.result },
  { header: 'Balance', kind: 'money' as const, render: (f: Flow) => f.balance.toLocaleString('en-US') },
  { header: 'Revenue', kind: 'money' as const, render: (f: Flow) => f.revenue.toLocaleString('en-US') },
  { header: 'Expense', kind: 'money' as const, render: (f: Flow) => f.expense.toLocaleString('en-US') },
  { header: 'Entries', kind: 'number' as const, render: (f: Flow) => f.entries },
  { header: 'Closed', kind: 'date' as const, render: (f: Flow) => f.closed },
];

const campaignList = {
  getKey: (c: Campaign) => c.id,
  getRowLabel: (c: Campaign) => c.name.slice(0, 24),
  items: campaigns,
  columns: campaignColumns,
  onEdit: noop,
  onDelete: noop,
  rowActions: () => [{ key: 'drafts', label: 'Generate drafts', onClick: noop }],
  itemNoun: 'campaigns',
};

type Review = { id: string; subject: string; reason: string; status: string; amount: number; country: string; opened: string; assignee: string };
const reviews: Review[] = [
  { id: 'rv-1', subject: 'Review of order ord-0001 (synthetic)', reason: 'Velocity: five orders from one device in ten minutes', status: 'Pending', amount: 1234.5, country: 'Brazil', opened: '2027-01-12 09:15', assignee: 'ada.admin@example.test' },
  { id: 'rv-2', subject: 'Case case-0002', reason: 'Mismatch between billing and shipping country', status: 'Pending', amount: 87, country: 'Portugal', opened: '2027-01-12 10:40', assignee: 'ben.kim@example.test' },
];
const reviewColumns = [
  { header: 'Subject', render: (r: Review) => r.subject },
  { header: 'Status', render: (r: Review) => <LariStatusTag status={r.status} /> },
  { header: 'Reason', render: (r: Review) => r.reason },
  { header: 'Amount', kind: 'money' as const, render: (r: Review) => `US$ ${r.amount.toLocaleString('en-US')}` },
  { header: 'Country', render: (r: Review) => r.country },
  { header: 'Opened', kind: 'date' as const, render: (r: Review) => r.opened },
  { header: 'Assignee', render: (r: Review) => r.assignee },
];
const queueColumns = [
  { header: 'Case', render: (r: Review) => r.subject },
  { header: 'Status', render: (r: Review) => <LariStatusTag status={r.status} /> },
  { header: 'Amount', kind: 'money' as const, priority: 1 as const, render: (r: Review) => `US$ ${(r.amount * 1000).toLocaleString('en-US')}.00` },
  { header: 'Exposure', kind: 'money' as const, priority: 1 as const, render: (r: Review) => `US$ ${(r.amount * 7000).toLocaleString('en-US')}.00` },
  { header: 'Opened', kind: 'date' as const, priority: 1 as const, render: (r: Review) => r.opened },
];
const reviewList = {
  getKey: (r: Review) => r.id,
  getRowLabel: (r: Review) => r.subject,
  items: reviews,
  columns: reviewColumns,
  layout: 'rows' as const,
  rowActions: () => [
    { key: 'approve', label: 'Approve', primary: true, showLabel: true, onClick: noop },
    { key: 'deny', label: 'Deny', danger: true, keepInline: true, showLabel: true, onClick: noop },
  ],
  maxRowActions: 3,
  itemNoun: 'reviews',
};

/** The three adaptive layouts of LariDataTable at the container widths of the console, with extreme data. */
export function AdaptiveLists() {
  return (
    <>
      <Block title="Record rows (layout A) in a 320 px container: stacked, primary action as an icon, long name and 60 character word wrap">
        <div className="gallery-adaptive gallery-adaptive--w320"><LariDataTable {...campaignList} aria-label="Campaigns 320" /></div>
      </Block>
      <Block title="Record rows with wide fields and inline decisions at 375 and 390 px: the title keeps a readable width, the decisions go under it, density compact is shorter">
        <Flex vertical gap="large">
          <div className="gallery-adaptive gallery-adaptive--w375"><LariDataTable {...reviewList} aria-label="Reviews 375" /></div>
          <div className="gallery-adaptive gallery-adaptive--w390"><LariDataTable {...reviewList} aria-label="Reviews 390 compact" density="compact" /></div>
          <div className="gallery-adaptive gallery-adaptive--w375"><LariDataTable {...reviewList} columns={queueColumns} layout="table" aria-label="Queue 375" /></div>
        </Flex>
      </Block>
      <Block title="Record rows in a 672 px container (768 px window): title, status and action, fields on the second line">
        <div className="gallery-adaptive gallery-adaptive--w672"><LariDataTable {...campaignList} aria-label="Campaigns 672" onSelect={noop} /></div>
      </Block>
      <Block title="Record rows in a 1232 px container (1920 px window): aligned zones, search, chip filter and sort">
        <div className="gallery-adaptive gallery-adaptive--w1232"><LariDataTable {...campaignList} aria-label="Campaigns 1232" getSearchText={(c: Campaign) => c.name}
          chipFilter={{ label: 'Status filter', get: (c: Campaign) => c.status, options: [{ value: 'Active', label: 'Active' }, { value: 'Paused', label: 'Paused' }, { value: 'Draft', label: 'Draft' }] }} /></div>
      </Block>
      <Block title="Priority table (layout B): 320 (too narrow for the title, so record rows), 604, 892 and 1232 px containers; low-priority columns move to the row detail">
        <Flex vertical gap="large">
          {([['w320', 320], ['w604', 604], ['w892', 892], ['w1232', 1232]] as const).map(([cls, width]) => (
            <div key={cls} className={`gallery-adaptive gallery-adaptive--${cls}`}>
              <LariDataTable getKey={(f: Flow) => f.id} items={flows} columns={flowColumns} layout="table" aria-label={`Cash flow ${width}`} onEdit={noop} />
            </div>
          ))}
        </Flex>
      </Block>
      <Block title="Master-detail (layout C): docked panel in a 1232 px container, drawer in a 672 px one">
        <Flex vertical gap="large">
          {([['w1232', 'Docked'], ['w672', 'Drawer']] as const).map(([cls, label]) => (
            <div key={cls} className={`gallery-adaptive gallery-adaptive--${cls}`}>
              <LariDataTable {...campaignList} aria-label={`Audit ${label}`}
                detail={{ render: (c: Campaign) => ({ title: c.name, fields: [['Budget', `R$ ${c.budget.toLocaleString('en-US')}`], ['Channels', c.channels], ['Fingerprint', c.fingerprint]] }), emptyHint: 'Choose a campaign to see its fields and actions.' }} />
            </div>
          ))}
        </Flex>
      </Block>
      <Block title="States: loading, error with Retry, partial, empty with an action">
        <Flex vertical gap="large">
          <div className="gallery-adaptive gallery-adaptive--w672"><LariDataTable {...campaignList} state={{ status: 'loading' }} /></div>
          <div className="gallery-adaptive gallery-adaptive--w672"><LariDataTable {...campaignList} state={{ status: 'error', error: 'The campaigns could not be loaded. Check the connection and try again.', onRetry: noop }} /></div>
          <div className="gallery-adaptive gallery-adaptive--w672"><LariDataTable {...campaignList} state={{ status: 'partial', error: 'One source did not answer, so the list may be incomplete.' }} /></div>
          <div className="gallery-adaptive gallery-adaptive--w672"><LariDataTable {...campaignList} items={[]} state={{ status: 'ready', empty: { title: 'No campaigns yet', description: 'A campaign groups content, budget and channels.', action: { label: 'New campaign', onClick: noop } } }} /></div>
        </Flex>
      </Block>
    </>
  );
}

export function ApprovalCard() {
  const paused = (overrides: Record<string, unknown>) => ({ id: 'call', toolName: 'media_generate_image', arguments: '', sequence: 1, status: 'pending_approval' as const, ...overrides });
  const longPrompt = `Photorealistic portrait of a scientist reading a paper under warm morning light, shallow depth of field, ${LONG}`;
  return (
    <>
      <Block title="Paused tool call: sentence from the arguments, labelled rows, raw JSON under Technical details">
        <ToolCallView
          tool={paused({ arguments: JSON.stringify({ brandId: '3f2b8c1e-5a4d-4c6e-9b7a-1d2e3f4a5b6c', aspectRatio: '4:5', prompt: longPrompt }) })}
          onApprove={noop}
        />
      </Block>
      <Block title="Paused tool call with a label written for the call">
        <ToolCallView
          tool={paused({ toolName: 'api_issue_refund_01a2144487f9', annotationText: 'Refund order 1042 for 5.00 USD', arguments: JSON.stringify({ orderId: 1042, amount: 5, currency: 'USD' }) })}
          onApprove={noop}
        />
      </Block>
      <Block title="Paused tool call without arguments">
        <ToolCallView tool={paused({ toolName: 'generate_guid', arguments: '{}' })} onApprove={noop} />
      </Block>
    </>
  );
}
