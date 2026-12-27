import React from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { LariPageHeader } from './LariPageHeader';

const long = 'The videos of the video channels, newest change first. Creative Studio videos are under Content.';

describe('the page header on a phone', () => {
  it('puts the description behind an information icon beside the title', () => {
    render(<LariPageHeader title="Productions" subtitle={long} />);
    const icon = screen.getByRole('button', { name: 'About this page' });
    expect(icon.closest('.lari-page-header__title-line')).not.toBeNull();
    expect(icon).toHaveAttribute('aria-expanded', 'false');
    fireEvent.click(icon);
    expect(screen.getByText(long)).toHaveClass('lari-page-header__subtitle--open');
    expect(icon).toHaveAttribute('aria-expanded', 'true');
    fireEvent.click(icon);
    expect(screen.getByText(long)).not.toHaveClass('lari-page-header__subtitle--open');
    // No text "More" link is left under the title.
    expect(screen.queryByRole('button', { name: 'More' })).toBeNull();
  });

  it('offers the icon for a short description too, and none without one', () => {
    const { rerender } = render(<LariPageHeader title="Productions" subtitle="The videos." />);
    expect(screen.getByRole('button', { name: 'About this page' })).toBeInTheDocument();
    rerender(<LariPageHeader title="Productions" />);
    expect(screen.queryByRole('button', { name: 'About this page' })).toBeNull();
    rerender(<LariPageHeader title="Productions" subtitle="The videos." hideSubtitle />);
    expect(screen.queryByRole('button', { name: 'About this page' })).toBeNull();
  });

  it('marks a two-step breadcrumb as repeating the title, and keeps a deeper one', () => {
    const { container, rerender } = render(<LariPageHeader title="Productions" breadcrumb={[{ label: 'Videos' }, { label: 'Productions' }]} />);
    expect(container.querySelector('.lari-page-header__breadcrumb--short')).not.toBeNull();
    rerender(<LariPageHeader title="Cats" breadcrumb={[{ label: 'Videos' }, { label: 'Productions', path: '/p' }, { label: 'Cats' }]} />);
    expect(container.querySelector('.lari-page-header__breadcrumb--short')).toBeNull();
  });
});
