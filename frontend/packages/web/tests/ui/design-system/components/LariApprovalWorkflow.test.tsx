import { expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { render, screen } from '@testing-library/react';
import { LariApprovalWorkflow } from '../../../../dist/design-system/components/LariApprovalWorkflow.js';
import { readAppStyles } from '../../../appStyles.mjs';

test('wraps the status row so a long status and extra children never widen the card', () => {
  const { container } = render(
    <LariApprovalWorkflow status={'A long status label '.repeat(4)} onApprove={() => undefined}>
      <span>Extra child</span>
    </LariApprovalWorkflow>
  );

  const statusRow = screen.getByText('Extra child').closest('.ant-space');
  expect(statusRow).toHaveStyle({ flexWrap: 'wrap' });
  expect(container.firstElementChild).toHaveClass('lari-u-min-width-0');

  const css = readAppStyles('dist');
  const rule = css.match(/\.lari-approval-workflow \.ant-tag\s*\{([^}]*)\}/);
  expect(rule).not.toBeNull();
  expect(rule![1]).toMatch(/max-width:\s*100%/);
  expect(rule![1]).toMatch(/overflow-wrap:\s*anywhere/);
});

test('prints the status once, and not at all when the caller shows it already', () => {
  const { rerender } = render(<LariApprovalWorkflow status="In review" />);
  expect(screen.getAllByText('In review')).toHaveLength(1);
  rerender(<LariApprovalWorkflow status="In review" showStatus={false} />);
  expect(screen.queryByText('In review')).not.toBeInTheDocument();
});
