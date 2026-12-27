import fs from 'node:fs';
import path from 'node:path';
import React from 'react';
import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariList, LariListRow } from '../../../../dist/design-system/components/LariListRow.js';
import { readAppStyles } from '../../../appStyles.mjs';

const css = readAppStyles('src').replace(/\r\n/g, '\n');
const block = (selector: string) => {
  const start = css.indexOf(`${selector} {`);
  return start < 0 ? '' : css.slice(start, css.indexOf('}', start) + 1);
};

describe('LariListRow', () => {
  it('shows the title, at most three labelled values and the named actions, and selects the row', () => {
    const onSelect = vi.fn();
    const onApprove = vi.fn();
    render(
      <LariList label="Waiting">
        <LariListRow
          title="Publish post"
          fields={['One', 'Two', 'Three', 'Four'].map((label) => ({ label, value: `${label} value` }))}
          actions={[{ key: 'approve', label: 'Approve', onClick: onApprove }]}
          rowLabel="Publish post"
          onSelect={onSelect}
        />
      </LariList>,
    );

    expect(screen.getByText('Three value')).toBeInTheDocument();
    expect(screen.queryByText('Four value')).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'Approve Publish post' }));
    expect(onApprove).toHaveBeenCalledTimes(1);
    expect(onSelect).not.toHaveBeenCalled();

    fireEvent.click(screen.getByText('Publish post'));
    expect(onSelect).toHaveBeenCalledTimes(1);
  });
});

// jsdom lays nothing out, so "a badge takes one line" and "columns do not overlap" are held by the stylesheet rules.
describe('badge and list row stylesheet', () => {
  it('never breaks a badge into a second line', () => {
    const tag = block('.lari-status-tag.ant-tag');
    expect(tag).toContain('white-space: nowrap');
    expect(tag).not.toContain('overflow-wrap: anywhere');
    expect(block('.lari-list-row .ant-tag')).toContain('white-space: nowrap');
  });

  it('gives the columns a minimum width and stacks them in a narrow container', () => {
    expect(block('.lari-list-row')).toMatch(/minmax\(16rem, 2fr\) minmax\(18rem, 1\.5fr\) max-content/);
    expect(css).toMatch(/@container lari-list \(max-width: 899px\) \{\s*\.lari-list-row \{\s*grid-template-columns: minmax\(0, 1fr\)/);
  });
});
