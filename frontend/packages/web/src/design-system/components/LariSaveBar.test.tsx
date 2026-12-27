import { fireEvent, render, screen } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { LariSaveBar } from './LariSaveBar';

describe('the save bar', () => {
  it('is absent while nothing changed', () => {
    const { container } = render(<LariSaveBar dirty={false} onSave={() => undefined} onDiscard={() => undefined} />);

    expect(container).toBeEmptyDOMElement();
  });

  it('saves or discards the change', () => {
    const onSave = vi.fn();
    const onDiscard = vi.fn();
    render(<LariSaveBar dirty onSave={onSave} onDiscard={onDiscard} />);

    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));

    expect(onSave).toHaveBeenCalledOnce();
    expect(onDiscard).toHaveBeenCalledOnce();
  });

  it('says why it cannot save', () => {
    render(<LariSaveBar dirty blockedReason="Fill every field" onSave={() => undefined} onDiscard={() => undefined} />);

    expect(screen.getByRole('button', { name: 'Save' })).toBeDisabled();
    expect(screen.getByText('Fill every field')).toBeInTheDocument();
  });
});
