import { expect, test } from 'vitest';
import React from 'react';
import fs from 'node:fs';
import path from 'node:path';
import { render, screen } from '@testing-library/react';
import { LariTableTitle } from '../../../../dist/design-system/components/LariTableTitle.js';
import { LariCodeBlock } from '../../../../dist/design-system/components/LariCodeBlock.js';
import { readAppStyles } from '../../../appStyles.mjs';

const css = readAppStyles('dist');

function ruleFor(selector: string) {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const match = css.match(new RegExp(`(?:^|\\})\\s*${escaped}\\s*\\{([^}]*)\\}`));
  return match ? match[1] : null;
}

test('does not render an avatar square when there is no icon', () => {
  const { container } = render(<LariTableTitle title="Agent" description="meta" />);
  expect(container.querySelector('.ant-avatar')).toBeNull();
  expect(screen.getByText('Agent')).toBeInTheDocument();
});

test('renders the avatar only when an icon is given', () => {
  const { container } = render(<LariTableTitle icon={<span>i</span>} title="Agent" />);
  expect(container.querySelector('.ant-avatar')).not.toBeNull();
});

test('separates the title from the supporting text with a gap', () => {
  const { container } = render(<LariTableTitle title="Agent" description="meta" />);
  expect(container.querySelector('.lari-table-title__text')).not.toBeNull();
  expect(ruleFor('.lari-table-title__text')).toMatch(/gap:\s*[1-9]/);
});

test('code block wraps long lines inside its card without depending on ToolCallView styles', () => {
  const { container } = render(<LariCodeBlock code={'x'.repeat(500)} />);
  expect(container.querySelector('.lari-code-block pre')).not.toBeNull();
  const rule = ruleFor('.lari-code-block pre');
  expect(rule).toMatch(/overflow-x:\s*auto/);
  expect(rule).toMatch(/white-space:\s*pre-wrap/);
  expect(rule).toMatch(/overflow-wrap:\s*anywhere/);
  expect(ruleFor('.lari-code-block')).toMatch(/min-width:\s*0/);
});
