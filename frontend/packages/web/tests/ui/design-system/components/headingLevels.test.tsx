import { describe, expect, test } from 'vitest';
import React from 'react';
import { readFileSync } from 'node:fs';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { LariAdminCard } from '../../../../dist/design-system/components/LariAdminCard.js';
import { LariDataTable } from '../../../../dist/design-system/components/LariDataTable.js';
import { LariDrawer } from '../../../../dist/design-system/components/LariDrawer.js';
import { LariFormSection } from '../../../../dist/design-system/components/LariForm.js';
import { LariSectionTitle } from '../../../../dist/design-system/components/LariSectionTitle.js';
import { LariHeadingLevelContext, LariSectionTitle as PublicSectionTitle } from '../../../../dist/ui.js';
import { AgentEditorGroup } from '../../../../dist/features/admin-agents/AgentEditorDialog.js';
import { readAppStyles } from '../../../appStyles.mjs';

interface Row {
  id: string;
  name: string;
}

const rows: Row[] = [{ id: 'r1', name: 'Spring launch' }];
const columns = [{ header: 'Name', render: (row: Row) => row.name }];
const detail = { render: (row: Row) => ({ title: row.name, fields: [] as [string, string][] }) };

const table = (headingLevel?: 2 | 3 | 4 | 5) => (
  <LariDataTable items={rows} getKey={(row: Row) => row.id} columns={columns} detail={{ ...detail, headingLevel }} containerWidth={1232} />
);

async function openPanelTitle() {
  await userEvent.click(screen.getByRole('button', { name: 'Spring launch' }));
  return screen.getByRole('heading', { name: 'Spring launch' });
}

describe('LariAdminCard title level', () => {
  test('is a level-2 heading by default, with the size class of the card title', () => {
    render(<LariAdminCard title="Budgets">content</LariAdminCard>);
    expect(screen.getByRole('heading', { level: 2, name: 'Budgets' })).toHaveClass('lari-admin-card__title');
  });

  test.each([3, 4, 5] as const)('can be set to level %i and keeps the size class', (level) => {
    render(<LariAdminCard title="Budgets" headingLevel={level}>content</LariAdminCard>);
    expect(screen.getByRole('heading', { level, name: 'Budgets' })).toHaveClass('lari-admin-card__title');
  });

  test('the size class fixes the size, so the level does not change it', () => {
    const css = readAppStyles('src');
    const rule = /\.ant-typography\.lari-admin-card__title \{[^}]*\}/.exec(css)?.[0];
    expect(rule).toContain('font-size: var(--ant-font-size-heading-5);');
    expect(rule).toContain('line-height: var(--ant-line-height-heading-5);');
  });
});

describe('LariDataTable detail panel title level', () => {
  test('is a level-2 heading by default', async () => {
    render(table());
    const title = await openPanelTitle();
    expect(title.tagName).toBe('H2');
    expect(title).toHaveClass('lari-dt-detail__title');
  });

  test('can be set', async () => {
    render(table(3));
    const title = await openPanelTitle();
    expect(title.tagName).toBe('H3');
    expect(title).toHaveClass('lari-dt-detail__title');
  });
});

test('a page title, a card and a detail panel do not skip a heading level', async () => {
  const { container } = render(
    <main>
      <h1>Campaigns</h1>
      <LariAdminCard title="Live campaigns">{table()}</LariAdminCard>
    </main>,
  );
  await openPanelTitle();
  const result = await axe.run(container, { runOnly: { type: 'rule', values: ['heading-order'] } });
  expect(result.violations).toEqual([]);
  expect(result.passes.map((pass) => pass.id)).toContain('heading-order');
});

describe('section title levels', () => {
  const section = (title: string, headingLevel?: 2 | 3 | 4 | 5) => (
    <LariFormSection title={title} headingLevel={headingLevel}>fields</LariFormSection>
  );
  const level = (name: string) => screen.getByRole('heading', { name }).tagName;

  test('a form section and a compact title are level-2 headings under the page title', () => {
    render(<>{section('Retention')}<LariSectionTitle>Timeline</LariSectionTitle></>);
    expect(level('Retention')).toBe('H2');
    expect(screen.getByRole('heading', { name: 'Retention' })).toHaveClass('lari-form-section__title');
    expect(level('Timeline')).toBe('H2');
    expect(screen.getByRole('heading', { name: 'Timeline' })).toHaveClass('lari-section-title');
  });

  test('go one level deeper inside a titled card and inside a section, and can be set', () => {
    render(
      <>
        <LariAdminCard title="Policy">
          <LariFormSection title="Retention">
            <LariSectionTitle>Limits</LariSectionTitle>
          </LariFormSection>
          {section('Chosen', 5)}
        </LariAdminCard>
        <LariAdminCard>{section('In an untitled card')}</LariAdminCard>
      </>,
    );
    expect(level('Retention')).toBe('H3');
    expect(level('Limits')).toBe('H4');
    expect(level('Chosen')).toBe('H5');
    expect(level('In an untitled card')).toBe('H2');
  });

  test('a titled group of the agent editor is level 2 and its sections follow it', () => {
    render(
      <>
        <AgentEditorGroup id="model" title="Model settings">{section('Model parameters')}</AgentEditorGroup>
        <AgentEditorGroup id="identity">{section('Identity and model')}</AgentEditorGroup>
      </>,
    );
    expect(level('Model settings')).toBe('H2');
    expect(level('Model parameters')).toBe('H3');
    expect(level('Identity and model')).toBe('H2');
  });

  test('a drawer opened over a page does not skip a heading level', async () => {
    render(
      <main>
        <h1>Approvals</h1>
        <LariDrawer title="Action" onClose={() => undefined}>
          <LariSectionTitle>Timeline</LariSectionTitle>
          {section('Details')}
        </LariDrawer>
      </main>,
    );
    const result = await axe.run(document.body, { runOnly: { type: 'rule', values: ['heading-order'] } });
    expect(result.violations).toEqual([]);
    expect(result.passes.map((pass) => pass.id)).toContain('heading-order');
  });

  test('the package exports the title, which takes an id, and the level context', () => {
    render(
      <section aria-labelledby="limits-title">
        <LariHeadingLevelContext.Provider value={4}>
          <PublicSectionTitle id="limits-title">Limits</PublicSectionTitle>
        </LariHeadingLevelContext.Provider>
      </section>,
    );
    expect(screen.getByRole('heading', { level: 4, name: 'Limits' })).toHaveAttribute('id', 'limits-title');
    expect(screen.getByRole('region', { name: 'Limits' })).toBeInTheDocument();
  });

  test('the size classes fix the size, so the level does not change it', () => {
    const css = readAppStyles('src');
    const rule = /\.ant-typography\.lari-section-title \{[^}]*\}/.exec(css)?.[0];
    expect(rule).toContain('font-size: var(--ant-font-size-heading-5);');
    expect(rule).toContain('line-height: var(--ant-line-height-heading-5);');
  });
});
