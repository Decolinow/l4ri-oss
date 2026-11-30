import { describe, expect, test } from 'vitest';
import React from 'react';
import { render, screen } from '@testing-library/react';
import axe from 'axe-core';
import { LariStatusTag } from '../../../../dist/design-system/components/LariStatusTag.js';
import { LariBadgeCount } from '../../../../dist/design-system/components/LariBadgeCount.js';

const tagOf = (text: string) => screen.getByText(text).closest('.ant-tag') as HTMLElement;

describe('LariStatusTag', () => {
  test.each([
    ['Active', 'ant-tag-success'],
    ['Running', 'ant-tag-processing'],
    ['Degraded', 'ant-tag-warning'],
    ['Failed', 'ant-tag-error'],
  ])('%s takes the %s class', (status, expectedClass) => {
    render(<LariStatusTag status={status} />);
    expect(tagOf(status)).toHaveClass(expectedClass);
  });

  test('an unknown value is neutral: no colour class', () => {
    render(<LariStatusTag status="Tenant" />);
    expect(tagOf('Tenant').className).not.toMatch(/ant-tag-(success|processing|warning|error)/);
  });

  test('humanizes the status text', () => {
    render(<LariStatusTag status="NotDiscovered" />);
    expect(screen.getByText('Not discovered')).toBeInTheDocument();
    expect(screen.queryByText('NotDiscovered')).toBeNull();
  });

  test('an explicit tone wins over the status key', () => {
    render(<LariStatusTag status="Failed" tone="success" />);
    expect(tagOf('Failed')).toHaveClass('ant-tag-success');
  });

  test('a toneMap maps domain values and loses to an explicit tone', () => {
    const toneMap = { InReview: 'warning', Paid: 'success' } as const;
    const { rerender } = render(<LariStatusTag status="InReview" toneMap={toneMap} />);
    expect(tagOf('In review')).toHaveClass('ant-tag-warning');
    rerender(<LariStatusTag status="Paid" toneMap={toneMap} />);
    expect(tagOf('Paid')).toHaveClass('ant-tag-success');
    rerender(<LariStatusTag status="Paid" toneMap={toneMap} tone="error" />);
    expect(tagOf('Paid')).toHaveClass('ant-tag-error');
  });

  test('a value missing from the toneMap falls back to its own tone', () => {
    render(<LariStatusTag status="Failed" toneMap={{ Paid: 'success' }} />);
    expect(tagOf('Failed')).toHaveClass('ant-tag-error');
  });

  test('labels override the humanized text, matching the raw or the normalised value', () => {
    const { rerender } = render(<LariStatusTag status="RecencyImportance" labels={{ RecencyImportance: 'Recency + importance' }} />);
    expect(screen.getByText('Recency + importance')).toBeInTheDocument();
    rerender(<LariStatusTag status="pending_approval" labels={{ PendingApproval: 'Awaiting approval' }} />);
    expect(screen.getByText('Awaiting approval')).toBeInTheDocument();
    expect(tagOf('Awaiting approval')).toHaveClass('ant-tag-warning');
  });

  test('a value that is not an identifier keeps its text', () => {
    render(<LariStatusTag status="Pending review" />);
    expect(screen.getByText('Pending review')).toBeInTheDocument();
  });

  test('uses the shared responsive wrapping class and preserves a caller class', () => {
    render(<LariStatusTag status="A very long status label" className="custom-status" />);
    expect(tagOf('A very long status label')).toHaveClass('lari-status-tag', 'custom-status');
  });

  test('every tone renders text, never colour alone', () => {
    const tones = ['success', 'info', 'warning', 'error', 'neutral'] as const;
    render(<>{tones.map((tone) => <LariStatusTag key={tone} status={tone === 'neutral' ? 'Not set' : tone} tone={tone} />)}</>);
    const tags = document.querySelectorAll('.ant-tag');
    expect(tags).toHaveLength(5);
    for (const tag of tags) {
      expect((tag.textContent ?? '').trim().length).toBeGreaterThan(0);
    }
  });

  test('renders an optional icon next to the text', () => {
    render(<LariStatusTag status="Failed" icon={<span data-testid="status-icon" />} />);
    expect(screen.getByTestId('status-icon')).toBeInTheDocument();
    expect(screen.getByText('Failed')).toBeInTheDocument();
  });

  test('has no axe violations in any tone', async () => {
    const { container } = render(
      <main aria-label="Statuses">
        <LariStatusTag status="Active" />
        <LariStatusTag status="Running" />
        <LariStatusTag status="Degraded" />
        <LariStatusTag status="Failed" />
        <LariStatusTag status="NotDiscovered" />
        <LariBadgeCount count={120} />
      </main>,
    );
    // jsdom cannot compute colour contrast; the tone classes reuse antd tag colours covered by tokenContrast.test.ts.
    const results = await axe.run(container, { rules: { 'color-contrast': { enabled: false } } });
    expect(results.violations).toEqual([]);
  });
});

describe('LariBadgeCount', () => {
  test('shows the count', () => {
    render(<LariBadgeCount count={7} />);
    expect(screen.getByText('7')).toBeInTheDocument();
  });

  test('caps at the overflow value and keeps the full count in the title', () => {
    render(<LariBadgeCount count={120} />);
    expect(screen.getByText('99+')).toHaveAttribute('title', '120');
  });

  test('a custom overflow', () => {
    render(<LariBadgeCount count={11} overflow={9} />);
    expect(screen.getByText('9+')).toBeInTheDocument();
  });

  test('the overflow value itself is not capped', () => {
    render(<LariBadgeCount count={99} />);
    expect(screen.getByText('99')).toBeInTheDocument();
  });

  test('zero is shown and negative or non-finite counts become zero', () => {
    const { rerender } = render(<LariBadgeCount count={0} />);
    expect(screen.getByText('0')).toBeInTheDocument();
    rerender(<LariBadgeCount count={-3} />);
    expect(screen.getByText('0')).toBeInTheDocument();
    rerender(<LariBadgeCount count={Number.NaN} />);
    expect(screen.getByText('0')).toBeInTheDocument();
  });

  test('formats thousands with the locale', () => {
    render(<LariBadgeCount count={1500} overflow={9999} />);
    expect(screen.getByText('1,500')).toBeInTheDocument();
  });
});
