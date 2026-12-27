import React from 'react';
import { describe, expect, it, test } from 'vitest';
import { render, screen } from '@testing-library/react';
import { ToolNameText, toolDisplay, toolLabel } from '../../../../dist/features/approvals/toolDisplay.js';
import { overrideAuthor } from '../../../../dist/features/admin-pricing/pricingModel.js';
import { readableActor } from '../../../../dist/utils/labels.js';
import { LariDateTimeCell } from '../../../../dist/design-system/components/LariDateTimeCell.js';

describe('toolDisplay', () => {
  it('strips the technical prefix and id suffix of an API tool', () => {
    expect(toolDisplay('api_issue_refund_01a2144487f9')).toEqual({ label: 'Issue refund', technical: 'api_issue_refund_01a2144487f9', isFriendly: true });
    expect(toolLabel('api_send_shipping_notice_01a214448805')).toBe('Send shipping notice');
  });

  it('handles MCP tools that carry a name hash and leaves other names alone', () => {
    expect(toolLabel('mcp_search_docs_0123456789ab_deadbeef')).toBe('Search docs');
    expect(toolLabel('generate_guid')).toBe('generate_guid');
    expect(toolLabel('api_no_suffix')).toBe('api_no_suffix');
    expect(toolLabel(null)).toBe('');
  });

  it('renders the friendly name and offers the exposed name as the tooltip target', () => {
    render(<ToolNameText toolName="api_issue_refund_01a2144487f9" strong />);
    expect(screen.getByText('Issue refund')).toBeInTheDocument();
    render(<ToolNameText toolName="generate_guid" />);
    expect(screen.getByText('generate_guid')).toBeInTheDocument();
  });
});

describe('who set something', () => {
  it('prefers the resolved name and never shows a raw user id', () => {
    const id = '01a21444-78e0-7510-839b-045f616adffb';
    expect(overrideAuthor({ updatedBy: id, updatedByName: 'Maria Example' })).toBe('Maria Example');
    expect(overrideAuthor({ updatedBy: id })).toBe('an administrator');
    expect(overrideAuthor({ updatedBy: '507f1f77bcf86cd799439011abcd' })).toBe('an administrator');
    expect(overrideAuthor({ updatedBy: 'ana' })).toBe('ana');
    expect(readableActor(id)).toBe('');
    expect(readableActor('system')).toBe('system');
  });
});

describe('LariDateTimeCell', () => {
  it('puts the date and the time on two lines and shows a dash for no value', () => {
    const { container } = render(<LariDateTimeCell value="2026-11-25T19:55:08Z" />);
    expect(container.querySelectorAll('.lari-datetime-cell > *').length).toBe(2);
    const empty = render(<LariDateTimeCell value={null} />);
    expect(empty.container.textContent).toBe('—');
  });
});

test('a delegation is named after the agent it hands the work to', () => {
  expect(toolLabel('delegate_to_QA Chat Api')).toBe('Delegate to QA Chat Api');
  expect(toolLabel('delegate_to_Research_Desk')).toBe('Delegate to Research Desk');
});
