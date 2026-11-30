import React from 'react';
import { Button, Flex, InputNumber } from 'antd';
import {
  LariDensity, LariFormField, LariFormFooter, LariFormGrid, LariFormInput, LariFormSection, LariFormSelect,
  LariFormTextarea, LariFormCheckbox, LariFormRadio, LariChoiceGroup, LariDataTable, LariFilterBar,
  LariFormNumber, LariFormToggleField, LariMultiSelect,
} from '@lari/web/ui';
import { Block } from './common';

const noop = () => {};
const perms = ['lari.read', 'lari.write', 'lari.admin'];

function ExampleForm({ density }: { density: 'comfortable' | 'compact' }) {
  const [choice, setChoice] = React.useState(['lari.read']);
  const [flags, setFlags] = React.useState({ memory: true, strict: false });
  return (
    <LariDensity density={density}>
      <div className="gallery-util-max-width-760px-c06a247" data-density={density} >
        <LariFormSection title="Model" description="Sampling settings applied to every run.">
          <LariFormGrid columns={4}>
            <LariFormField label="Temperature" hint="0 to 2"><LariFormInput defaultValue="0.7" /></LariFormField>
            <LariFormField label="Top P"><LariFormInput defaultValue="1" /></LariFormField>
            <LariFormField label="Top K"><LariFormInput defaultValue="40" /></LariFormField>
            <LariFormField label="Max tokens" required><LariFormInput defaultValue="4096" /></LariFormField>
          </LariFormGrid>
        </LariFormSection>
        <LariFormSection title="Identity">
          <LariFormGrid columns={2}>
            <LariFormField label="Name" required><LariFormInput defaultValue="Support agent" /></LariFormField>
            <LariFormField label="Provider">
              <LariFormSelect value="an"><option value="oa">OpenAI</option><option value="an">Anthropic</option></LariFormSelect>
            </LariFormField>
            <LariFormField label="Slug" error="Slug already used in another tenant"><LariFormInput defaultValue="support" /></LariFormField>
            <LariFormField label="Retries"><InputNumber className="gallery-util-width-100-16000cc" defaultValue={3}  /></LariFormField>
            <LariFormField label="Disabled"><LariFormInput disabled defaultValue="Read only" /></LariFormField>
            <LariFormField label="Description" span={2}><LariFormTextarea rows={2} defaultValue="Answers customer questions." /></LariFormField>
          </LariFormGrid>
          <Flex gap="large" wrap>
            <LariFormCheckbox checked={flags.memory} onChange={(e) => setFlags({ ...flags, memory: e.target.checked })}>Enable memory</LariFormCheckbox>
            <LariFormCheckbox disabled checked>Locked by policy</LariFormCheckbox>
            <LariFormRadio checked={flags.strict} onChange={() => setFlags({ ...flags, strict: !flags.strict })}>Strict mode</LariFormRadio>
          </Flex>
        </LariFormSection>
        <LariFormSection title="Access control">
          <Flex vertical gap="middle">
            <LariChoiceGroup compact={density === 'compact'} label="Permissions" values={perms} selected={choice} onChange={(v, c) => setChoice(c ? [...choice, v] : choice.filter((x) => x !== v))} />
            <LariChoiceGroup compact={density === 'compact'} disabled label="Permissions (disabled)" values={perms} selected={['lari.read']} onChange={noop} />
          </Flex>
        </LariFormSection>
        <LariFormFooter onCancel={noop} danger={<Button danger>Delete</Button>}>
          <Button type="primary">Save</Button>
        </LariFormFooter>
      </div>
    </LariDensity>
  );
}

function OptionsRowExample() {
  const [active, setActive] = React.useState(true);
  const [approval, setApproval] = React.useState(false);
  const [roles, setRoles] = React.useState<string[]>([]);
  const [permissions, setPermissions] = React.useState(['tools.execute', 'agents.read', 'agents.write']);
  return (
    <div className="gallery-util-max-width-760px-c06a247">
      <LariFormSection variant="card" title="Policy" description="Who may call the tool, and how it is run.">
        <LariFormGrid columns="auto">
          <LariFormToggleField label="Status" optionLabel="Active" checked={active} onChange={setActive} />
          <LariFormToggleField label="Approval" optionLabel="Require approval" checked={approval} onChange={setApproval} />
          <LariFormField label="Risk">
            <LariFormSelect aria-label="Tool risk" value="Privileged"><option>ReadOnly</option><option>Privileged</option></LariFormSelect>
          </LariFormField>
          <LariFormField label="Timeout (seconds)" hint="From 1 to 120.">
            <LariFormNumber min={1} max={120} defaultValue={30} />
          </LariFormField>
          <LariFormField label="Roles">
            <LariMultiSelect aria-label="Allowed roles" placeholder="Select allowed roles" options={[{ value: 'Administrator', label: 'Administrator' }, { value: 'Support', label: 'Support' }]} value={roles} onChange={setRoles} />
          </LariFormField>
          <LariFormField label="Permissions">
            <LariMultiSelect aria-label="Permissions" placeholder="Select permissions" options={['tools.execute', 'agents.read', 'agents.write', 'rag.read'].map((value) => ({ value, label: value }))} value={permissions} onChange={setPermissions} />
          </LariFormField>
        </LariFormGrid>
      </LariFormSection>
      <LariFormFooter onCancel={noop} blockedReason="Required: Friendly name, Description for the agent, Endpoint template" start={<small>The alias will be generated when saving.</small>}>
        <Button type="primary" disabled>Save API tool</Button>
      </LariFormFooter>
    </div>
  );
}

export function FormSystem() {
  return (
    <>
      <Block title="Options row: toggles, select, number and multi-selects share one grid, label row and control height">
        <OptionsRowExample />
      </Block>
      <Block title="Form system - comfortable (default, 40 px controls)">
        <ExampleForm density="comfortable" />
      </Block>
      <Block title="Form system - compact (32 px controls, for dense screens)">
        <ExampleForm density="compact" />
      </Block>
      <Block title="Filter bar and table in compact density">
        <LariDensity density="compact">
          <div data-density="compact">
            <LariFilterBar
              search={{ value: '', onChange: noop, placeholder: 'Search agents' }}
            />
            <LariDataTable density="compact" items={[{ id: '1', name: 'Support agent' }]} getKey={(item) => item.id} getSearchText={(item) => item.name} columns={[{ header: 'Name', render: (item) => item.name }]} />
          </div>
        </LariDensity>
      </Block>
    </>
  );
}
