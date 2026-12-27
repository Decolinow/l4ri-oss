import React from 'react';
import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { ApprovalSummary } from '../../../../dist/features/approvals/ApprovalSummary.js';

const threeLevels = {
  name: 'Launch carousel',
  brandId: 'brand-1',
  channel: 'instagram',
  visualSpecJson: '{"slides":[{"role":"cover","textSlots":[{"key":"headline","xPermille":74}]},{"role":"closing","textSlots":[]}]}',
};

describe('ApprovalSummary', () => {
  it('shows every value of a nested structure without opening anything', () => {
    const { container } = render(<ApprovalSummary arguments={threeLevels} nameValue={(key) => (key === 'brandId' ? 'Acme' : null)} />);
    expect(container.querySelector('details')).toBeNull();
    for (const text of ['Launch carousel', 'Acme', 'instagram', 'cover', 'closing', 'headline', '74']) {
      expect(screen.getByText(text)).toBeVisible();
    }
  });

  it('shows the amounts and addresses of items that have a name, not the names alone', () => {
    render(<ApprovalSummary arguments={{ payments: [{ name: 'ACME', amount: 1000000, url: 'https://pay.example.com/acme' }] }} />);
    for (const text of ['ACME', '1,000,000.00', 'https://pay.example.com/acme']) {
      expect(screen.getByText(text)).toBeVisible();
    }
  });

  it('neither clamps a long text nor closes an identifier', () => {
    const address = `https://example.com/${'a'.repeat(300)}`;
    const id = '0b6f2c1e-5a4d-4e8b-9c3a-1f2e3d4c5b6a';
    const { container } = render(<ApprovalSummary arguments={{ target: address, recordId: id }} />);
    expect(screen.getByText(address)).not.toHaveClass('lari-tool-args__text--cut');
    expect(screen.getByText(id)).toBeVisible();
    expect(screen.queryByRole('button', { name: /Show more/ })).toBeNull();
    expect(container.querySelector('details')).toBeNull();
  });

  it('shows a call with nothing nested as its arguments, with no details to open', () => {
    const { container } = render(<ApprovalSummary arguments={{ to: 'ana@example.com', options: { copy: true } }} />);
    expect(screen.getByText('ana@example.com')).toBeInTheDocument();
    expect(container.querySelector('details')).toBeNull();
  });
});
