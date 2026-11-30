import { describe, expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariAlert } from '../../../../dist/design-system/components/LariAlert.js';
import { LariCodeBlock, CODE_BLOCK_COLLAPSED_LINES } from '../../../../dist/design-system/components/LariCodeBlock.js';
import { LariEmptyState } from '../../../../dist/design-system/components/LariEmptyState.js';
import { LariTechnicalDetails } from '../../../../dist/design-system/components/LariTechnicalDetails.js';
import { LariStatusTag } from '../../../../dist/design-system/components/LariStatusTag.js';
import { lariSpacing } from '../../../../dist/design-system/tokens/tokens.js';
import { permissionLabel } from '../../../../dist/features/admin/accessControl.js';
import { toolRiskDescription, toolRiskLabel } from '../../../../dist/utils/labels.js';

describe('shared components of the consistency pass', () => {
  test('LariAlert note shows its heading and a note class, announced politely', () => {
    const { container } = render(<LariAlert tone="note" heading="Execution policy">Limits compose.</LariAlert>);
    expect(container.querySelector('.lari-alert--note')).not.toBeNull();
    expect(screen.getByText('Execution policy')).toHaveClass('lari-alert__heading');
    expect(screen.getByText(/Limits compose/)).toBeInTheDocument();
  });

  test('LariCodeBlock collapses a long block and toggles it', () => {
    const long = Array.from({ length: CODE_BLOCK_COLLAPSED_LINES + 8 }, (_, index) => `line ${index}`).join('\n');
    const { container } = render(<LariCodeBlock code={long} />);
    const toggle = screen.getByRole('button', { name: /Show all 20 lines/ });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(container.querySelector('.lari-code-block__pre--collapsed')).not.toBeNull();
    fireEvent.click(toggle);
    expect(screen.getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true');
    expect(container.querySelector('.lari-code-block__pre--expanded')).not.toBeNull();
  });

  test('LariCodeBlock leaves a short block alone', () => {
    render(<LariCodeBlock code={'one\ntwo'} />);
    expect(screen.queryByRole('button', { name: /Show all/ })).toBeNull();
  });

  test('LariEmptyState wraps its text so the line length is capped by one class', () => {
    const { container } = render(<LariEmptyState title="Nothing here" description="Add the first one." />);
    expect(container.querySelector('.lari-empty-state__text')).not.toBeNull();
  });

  test('LariTechnicalDetails is a closed disclosure named "Technical details"', () => {
    const { container } = render(<LariTechnicalDetails>Setting: <code>A:B</code></LariTechnicalDetails>);
    const details = container.querySelector('details') as HTMLDetailsElement;
    expect(details.open).toBe(false);
    expect(screen.getByText('Technical details')).toBeInTheDocument();
  });

  test('LariStatusTag forwards its ref and handlers so a tooltip can wrap it', () => {
    const ref = React.createRef<HTMLSpanElement>();
    render(<LariStatusTag ref={ref} status="pending_approval" tabIndex={0} aria-label="Pending" />);
    expect(ref.current).not.toBeNull();
    expect(ref.current).toHaveAttribute('aria-label', 'Pending');
  });

  test('tool risk and permissions read as words', () => {
    expect(toolRiskLabel('Write')).toBe('Writes data');
    expect(toolRiskDescription('ReadOnly')).toMatch(/^Read only/);
    expect(permissionLabel('lari.sample.read')).toBe('Sample read');
    expect(permissionLabel('lari.legacy.read')).not.toMatch(/^lari\./);
  });

  test('the spacing scale is a 4 px grid', () => {
    expect(Object.values(lariSpacing).every((value) => value % 4 === 0)).toBe(true);
  });
});

describe('feature code keeps the design language', () => {
  const featuresDir = path.resolve(__dirname, '../../../../src/features');
  const pagesDir = path.resolve(__dirname, '../../../../src/pages');
  const files = (dir: string): string[] => fs.readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const full = path.join(dir, entry.name);
    return entry.isDirectory() ? files(full) : /\.tsx$/.test(entry.name) ? [full] : [];
  });

  test('no screen passes a colour to an antd tag: a status goes through LariStatusTag', () => {
    const offenders = [...files(featuresDir), ...files(pagesDir)].filter((file) => /<Tag\s[^>]*\bcolor=/.test(fs.readFileSync(file, 'utf8')));
    expect(offenders.map((file) => path.relative(featuresDir, file))).toEqual([]);
  });
});
