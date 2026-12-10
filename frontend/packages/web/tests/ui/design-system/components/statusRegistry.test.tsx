import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { StatusTag, STATUS_LABELS, STATUS_TONES, isKnownStatus } from '../../../../dist/design-system/components/StatusRegistry.js';

function tagOf(text: string): HTMLElement {
  return screen.getByText(text).closest('.ant-tag') as HTMLElement;
}

describe('status registry', () => {
  it('knows a registered value and refuses an unregistered one', () => {
    expect(isKnownStatus('Approved')).toBe(true);
    expect(isKnownStatus('Madeup')).toBe(false);
  });

  it('gives a value the same tone whichever screen shows it', () => {
    render(
      <>
        <StatusTag status="Approved" />
        <StatusTag status="Pending" labels={{ Pending: 'Not reviewed' }} />
        <StatusTag status="WaitingReview" />
        <StatusTag status="Failed" />
        <StatusTag status="Archived" />
      </>,
    );
    expect(tagOf('Approved')).toHaveClass('ant-tag-success');
    expect(tagOf('Not reviewed')).toHaveClass('ant-tag-processing');
    expect(tagOf('Waiting for review')).toHaveClass('ant-tag-warning');
    expect(tagOf('Failed')).toHaveClass('ant-tag-error');
    expect(tagOf('Archived').className).not.toMatch(/ant-tag-(success|error|warning|processing)/);
  });

  it('keeps a tone for every registered value and wording for the long ones', () => {
    const tones = new Set(['success', 'info', 'warning', 'error', 'neutral']);
    expect(Object.values(STATUS_TONES).every((tone) => tones.has(tone))).toBe(true);
    expect(STATUS_LABELS.PendingApproval).toBe('Waiting for approval');
  });

  it('wraps the tag in a test id when one is given', () => {
    render(<StatusTag status="Live" testId="live-tag" />);
    expect(screen.getByTestId('live-tag')).toBeTruthy();
  });
});
